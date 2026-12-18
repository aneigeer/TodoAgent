using System.Data;
using Microsoft.Data.Sqlite;
using Serilog;

namespace TodoAgent.Infrastructure.Persistence;

/// <summary>
/// Manages SQLite connection lifecycle, one-time WAL activation, BEGIN IMMEDIATE write transactions,
/// and PRAGMA user_version schema migrations.
/// </summary>
internal sealed class SqliteConnectionContext : IDisposable
{
    public const int CurrentSchemaVersion = 8;

    private readonly string _connectionString;
    private readonly bool _isInMemory;
    private readonly ILogger? _logger;
    private readonly SemaphoreSlim _memoryConnectionGate = new(1, 1);
    private SqliteConnection? _sharedMemoryConnection;

    public SqliteConnectionContext(string connectionString, ILogger? logger = null)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new ArgumentException("Connection string cannot be empty.", nameof(connectionString));
        }

        _connectionString = connectionString;
        _isInMemory = connectionString.Contains(":memory:", StringComparison.OrdinalIgnoreCase);
        _logger = logger;
    }

    public async Task InitializeSchemaAsync(CancellationToken cancellationToken = default)
    {
        await ExecuteAsync(async connection =>
        {
            // Configure database-level WAL mode ONCE during initialization (never per-connection).
            if (!_isInMemory)
            {
                await using var walCmd = connection.CreateCommand();
                walCmd.CommandText = "PRAGMA journal_mode = WAL; PRAGMA synchronous = NORMAL;";
                await walCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            var currentVersion = await GetUserVersionAsync(connection, cancellationToken).ConfigureAwait(false);

            if (currentVersion < 1)
            {
                await RunTransactionalMigrationAsync(connection, 1, ApplyMigrationV1Async, cancellationToken).ConfigureAwait(false);
                currentVersion = 1;
            }

            if (currentVersion < 2)
            {
                await RunTransactionalMigrationAsync(connection, 2, ApplyMigrationV2Async, cancellationToken).ConfigureAwait(false);
                currentVersion = 2;
            }

            if (currentVersion < 3)
            {
                await RunTransactionalMigrationAsync(connection, 3, ApplyMigrationV3Async, cancellationToken).ConfigureAwait(false);
                currentVersion = 3;
            }

            if (currentVersion < 4)
            {
                await RunTransactionalMigrationAsync(connection, 4, ApplyMigrationV4Async, cancellationToken).ConfigureAwait(false);
                currentVersion = 4;
            }

            if (currentVersion < 5)
            {
                await RunTransactionalMigrationAsync(connection, 5, ApplyMigrationV5Async, cancellationToken).ConfigureAwait(false);
            }

            if (currentVersion < 6)
            {
                await RunTransactionalMigrationAsync(connection, 6, ApplyMigrationV6Async, cancellationToken).ConfigureAwait(false);
            }

            if (currentVersion < 7)
            {
                await RunTransactionalMigrationAsync(connection, 7, ApplyMigrationV7Async, cancellationToken).ConfigureAwait(false);
            }

            if (currentVersion < 8)
            {
                await RunTransactionalMigrationAsync(connection, 8, ApplyMigrationV8Async, cancellationToken).ConfigureAwait(false);
            }
        }, cancellationToken).ConfigureAwait(false);

        _logger?.Information(
            "SQLite Todo repository initialized (InMemory={IsInMemory}, SchemaVersion={Version})",
            _isInMemory,
            CurrentSchemaVersion);
    }

    public static SqliteTransaction BeginImmediateTransaction(SqliteConnection connection) =>
        connection.BeginTransaction(IsolationLevel.Serializable, deferred: false);

    public async Task ExecuteAsync(
        Func<SqliteConnection, Task> action,
        CancellationToken cancellationToken)
    {
        _ = await ExecuteAsync(async connection =>
        {
            await action(connection).ConfigureAwait(false);
            return true;
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<T> ExecuteAsync<T>(
        Func<SqliteConnection, Task<T>> action,
        CancellationToken cancellationToken)
    {
        if (_isInMemory)
        {
            await _memoryConnectionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_sharedMemoryConnection is null)
                {
                    _sharedMemoryConnection = new SqliteConnection(_connectionString);
                    await _sharedMemoryConnection.OpenAsync(cancellationToken).ConfigureAwait(false);
                    await ApplyPerConnectionPragmasAsync(_sharedMemoryConnection, isInMemory: true, cancellationToken)
                        .ConfigureAwait(false);
                }

                return await action(_sharedMemoryConnection).ConfigureAwait(false);
            }
            finally
            {
                _memoryConnectionGate.Release();
            }
        }

        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await ApplyPerConnectionPragmasAsync(connection, isInMemory: false, cancellationToken).ConfigureAwait(false);
        return await action(connection).ConfigureAwait(false);
    }

    public void Dispose()
    {
        _sharedMemoryConnection?.Dispose();
        _memoryConnectionGate.Dispose();
    }

    private static async Task<int> GetUserVersionAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "PRAGMA user_version;";
        var result = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return Convert.ToInt32(result, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task RunTransactionalMigrationAsync(
        SqliteConnection connection,
        int targetVersion,
        Func<SqliteConnection, SqliteTransaction, CancellationToken, Task> migrationAction,
        CancellationToken cancellationToken)
    {
        await using var transaction = BeginImmediateTransaction(connection);
        try
        {
            await migrationAction(connection, transaction, cancellationToken).ConfigureAwait(false);
            await SetUserVersionAsync(connection, transaction, targetVersion, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    private static async Task SetUserVersionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        int version,
        CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = $"PRAGMA user_version = {version};";
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ApplyMigrationV1Async(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        const string schemaSql = """
            CREATE TABLE IF NOT EXISTS todo_items (
                id TEXT PRIMARY KEY NOT NULL,
                title TEXT NOT NULL,
                notes TEXT NOT NULL DEFAULT '',
                status INTEGER NOT NULL,
                priority INTEGER NOT NULL,
                due_date TEXT NULL,
                tags_json TEXT NOT NULL DEFAULT '[]',
                tags_text TEXT NOT NULL DEFAULT '',
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL,
                completed_at TEXT NULL,
                assignee_id TEXT NULL,
                assignee_name TEXT NULL,
                assigned_by_id TEXT NULL,
                assigned_by_name TEXT NULL
            );

            CREATE INDEX IF NOT EXISTS idx_todo_items_status_due_date
                ON todo_items (status, due_date);

            CREATE INDEX IF NOT EXISTS idx_todo_items_updated_at
                ON todo_items (updated_at);

            CREATE TABLE IF NOT EXISTS todo_subtasks (
                id TEXT PRIMARY KEY NOT NULL,
                task_id TEXT NOT NULL,
                title TEXT NOT NULL,
                is_completed INTEGER NOT NULL DEFAULT 0,
                sort_order INTEGER NOT NULL DEFAULT 0,
                FOREIGN KEY (task_id) REFERENCES todo_items(id) ON DELETE CASCADE
            );

            CREATE INDEX IF NOT EXISTS idx_todo_subtasks_task_id
                ON todo_subtasks (task_id, sort_order);

            CREATE TABLE IF NOT EXISTS team_members (
                id TEXT PRIMARY KEY NOT NULL,
                name TEXT NOT NULL,
                role INTEGER NOT NULL DEFAULT 1,
                skills_json TEXT NOT NULL DEFAULT '[]',
                is_active INTEGER NOT NULL DEFAULT 1,
                created_at TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS team_sync_sessions (
                member_id TEXT PRIMARY KEY NOT NULL,
                device_credential_hash TEXT NOT NULL,
                session_token_hash TEXT NOT NULL,
                updated_at TEXT NOT NULL,
                expires_at TEXT NULL,
                FOREIGN KEY (member_id) REFERENCES team_members(id) ON DELETE CASCADE
            );

            CREATE INDEX IF NOT EXISTS idx_team_sync_sessions_token_hash
                ON team_sync_sessions (session_token_hash);

            CREATE VIRTUAL TABLE IF NOT EXISTS todo_items_fts USING fts5(
                title,
                notes,
                tags_text,
                content='todo_items',
                content_rowid='rowid',
                tokenize='trigram'
            );

            CREATE TRIGGER IF NOT EXISTS trg_todo_items_ai AFTER INSERT ON todo_items BEGIN
                INSERT INTO todo_items_fts(rowid, title, notes, tags_text)
                VALUES (new.rowid, new.title, new.notes, new.tags_text);
            END;

            CREATE TRIGGER IF NOT EXISTS trg_todo_items_ad AFTER DELETE ON todo_items BEGIN
                INSERT INTO todo_items_fts(todo_items_fts, rowid, title, notes, tags_text)
                VALUES ('delete', old.rowid, old.title, old.notes, old.tags_text);
            END;

            CREATE TRIGGER IF NOT EXISTS trg_todo_items_au AFTER UPDATE ON todo_items BEGIN
                INSERT INTO todo_items_fts(todo_items_fts, rowid, title, notes, tags_text)
                VALUES ('delete', old.rowid, old.title, old.notes, old.tags_text);
                INSERT INTO todo_items_fts(rowid, title, notes, tags_text)
                VALUES (new.rowid, new.title, new.notes, new.tags_text);
            END;
            """;

        await using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = transaction;
            cmd.CommandText = schemaSql;
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await EnsureColumnExistsAsync(connection, transaction, "todo_items", "assignee_id", "TEXT NULL", cancellationToken).ConfigureAwait(false);
        await EnsureColumnExistsAsync(connection, transaction, "todo_items", "assignee_name", "TEXT NULL", cancellationToken).ConfigureAwait(false);
        await EnsureColumnExistsAsync(connection, transaction, "todo_items", "assigned_by_id", "TEXT NULL", cancellationToken).ConfigureAwait(false);
        await EnsureColumnExistsAsync(connection, transaction, "todo_items", "assigned_by_name", "TEXT NULL", cancellationToken).ConfigureAwait(false);

        await using var idxCmd = connection.CreateCommand();
        idxCmd.Transaction = transaction;
        idxCmd.CommandText = "CREATE INDEX IF NOT EXISTS idx_todo_items_assignee_id ON todo_items (assignee_id);";
        await idxCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ApplyMigrationV2Async(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        await EnsureColumnExistsAsync(connection, transaction, "team_sync_sessions", "expires_at", "TEXT NULL", cancellationToken)
            .ConfigureAwait(false);

        // Enforce case-insensitive unique member names and referential name sync triggers.
        const string v2Sql = """
            CREATE UNIQUE INDEX IF NOT EXISTS idx_team_members_name_nocase
                ON team_members (name COLLATE NOCASE);

            CREATE TRIGGER IF NOT EXISTS trg_team_members_au_sync_name
            AFTER UPDATE OF name ON team_members
            WHEN old.name <> new.name
            BEGIN
                UPDATE todo_items SET assignee_name = new.name WHERE assignee_id = new.id;
                UPDATE todo_items SET assigned_by_name = new.name WHERE assigned_by_id = new.id;
            END;

            CREATE TRIGGER IF NOT EXISTS trg_team_members_ad_clear_assignee
            AFTER DELETE ON team_members
            BEGIN
                UPDATE todo_items SET assignee_id = NULL, assignee_name = NULL WHERE assignee_id = old.id;
            END;
            """;

        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = v2Sql;
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ApplyMigrationV3Async(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        const string v3Sql = """
            CREATE TABLE IF NOT EXISTS todo_embeddings (
                task_id TEXT PRIMARY KEY NOT NULL,
                model TEXT NOT NULL,
                content_hash TEXT NOT NULL,
                dimensions INTEGER NOT NULL,
                vector_blob BLOB NOT NULL,
                updated_at TEXT NOT NULL,
                FOREIGN KEY (task_id) REFERENCES todo_items(id) ON DELETE CASCADE
            );

            CREATE TABLE IF NOT EXISTS agent_runs (
                run_id TEXT PRIMARY KEY NOT NULL,
                status TEXT NOT NULL,
                plan_json TEXT NOT NULL,
                trace_json TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS undo_history (
                entry_id TEXT PRIMARY KEY NOT NULL,
                stack_kind TEXT NOT NULL,
                sort_order INTEGER NOT NULL,
                batch_json TEXT NOT NULL,
                created_at TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS idx_undo_history_stack_order
                ON undo_history (stack_kind, sort_order);
            """;

        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = v3Sql;
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ApplyMigrationV4Async(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        // Upgrade todo_embeddings to composite primary key (task_id, model) so multiple embedding models coexist cleanly.
        const string v4Sql = """
            CREATE TABLE IF NOT EXISTS todo_embeddings_v4 (
                task_id TEXT NOT NULL,
                model TEXT NOT NULL,
                content_hash TEXT NOT NULL,
                dimensions INTEGER NOT NULL,
                vector_blob BLOB NOT NULL,
                updated_at TEXT NOT NULL,
                PRIMARY KEY (task_id, model),
                FOREIGN KEY (task_id) REFERENCES todo_items(id) ON DELETE CASCADE
            );

            INSERT OR REPLACE INTO todo_embeddings_v4 (task_id, model, content_hash, dimensions, vector_blob, updated_at)
            SELECT task_id, model, content_hash, dimensions, vector_blob, updated_at
            FROM todo_embeddings;

            DROP TABLE todo_embeddings;
            ALTER TABLE todo_embeddings_v4 RENAME TO todo_embeddings;

            CREATE INDEX IF NOT EXISTS idx_todo_embeddings_model
                ON todo_embeddings (model);
            """;

        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = v4Sql;
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ApplyMigrationV5Async(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        // v5: durable sync_revisions, indexed todo_tags, and CJK/token bigram FTS5 index for 2-char Chinese & mixed short-token BM25 search.
        const string v5Sql = """
            CREATE TABLE IF NOT EXISTS sync_revisions (
                scope_key TEXT PRIMARY KEY NOT NULL,
                revision INTEGER NOT NULL
            );

            INSERT OR IGNORE INTO sync_revisions (scope_key, revision) VALUES ('global', 1);
            INSERT OR IGNORE INTO sync_revisions (scope_key, revision) VALUES ('roster', 1);

            CREATE TABLE IF NOT EXISTS todo_tags (
                task_id TEXT NOT NULL,
                tag_lower TEXT NOT NULL,
                PRIMARY KEY (task_id, tag_lower),
                FOREIGN KEY (task_id) REFERENCES todo_items(id) ON DELETE CASCADE
            );

            CREATE INDEX IF NOT EXISTS idx_todo_tags_tag_lower
                ON todo_tags (tag_lower);

            CREATE VIRTUAL TABLE IF NOT EXISTS todo_items_fts_bigrams USING fts5(
                task_id UNINDEXED,
                title_tokens,
                notes_tokens,
                tags_tokens,
                tokenize='unicode61'
            );

            CREATE INDEX IF NOT EXISTS idx_agent_runs_status_updated
                ON agent_runs (status, updated_at DESC);
            """;

        await using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = transaction;
            cmd.CommandText = v5Sql;
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        // Backfill todo_tags and todo_items_fts_bigrams for any existing rows upgraded from v4.
        var existingRows = new List<(string Id, string Title, string Notes, string TagsJson)>();
        await using (var selCmd = connection.CreateCommand())
        {
            selCmd.Transaction = transaction;
            selCmd.CommandText = "SELECT id, title, notes, tags_json FROM todo_items";
            await using var reader = await selCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                existingRows.Add((
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3)));
            }
        }

        foreach (var row in existingRows)
        {
            var tags = System.Text.Json.JsonSerializer.Deserialize<List<string>>(row.TagsJson) ?? [];
            await SqliteTodoTaskStore.SyncNormalizedTagsAndBigramsAsync(
                connection,
                transaction,
                row.Id,
                row.Title,
                row.Notes,
                tags,
                cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task ApplyMigrationV6Async(
        SqliteConnection connection, SqliteTransaction transaction, CancellationToken cancellationToken)
    {
        connection.CreateFunction<string, string>("todoagent_title_key", SqliteTodoTaskStore.NormalizeTitleKey, isDeterministic: true);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            ALTER TABLE todo_items ADD COLUMN title_key TEXT;
            UPDATE todo_items SET title_key = todoagent_title_key(title);
            CREATE INDEX idx_todo_items_active_title_key ON todo_items(title_key) WHERE status IN (0, 1);
            CREATE TRIGGER todo_items_invalidate_title_key AFTER UPDATE OF title ON todo_items
            WHEN old.title <> new.title AND old.title_key IS new.title_key
            BEGIN
                UPDATE todo_items SET title_key = NULL WHERE id = new.id;
            END;
            """;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ApplyMigrationV7Async(
        SqliteConnection connection, SqliteTransaction transaction, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE TABLE todo_search_changes (revision INTEGER PRIMARY KEY AUTOINCREMENT, task_id TEXT NOT NULL);
            CREATE TRIGGER todo_search_items_insert AFTER INSERT ON todo_items BEGIN
                INSERT INTO todo_search_changes(task_id) VALUES (new.id);
                DELETE FROM todo_search_changes WHERE revision <= last_insert_rowid() - 4096;
            END;
            CREATE TRIGGER todo_search_items_delete AFTER DELETE ON todo_items BEGIN
                INSERT INTO todo_search_changes(task_id) VALUES (old.id);
                DELETE FROM todo_search_changes WHERE revision <= last_insert_rowid() - 4096;
            END;
            CREATE TRIGGER todo_search_items_update AFTER UPDATE OF title, notes, tags_text, status ON todo_items
            WHEN old.title <> new.title OR old.notes <> new.notes OR old.tags_text <> new.tags_text OR old.status <> new.status
            BEGIN
                INSERT INTO todo_search_changes(task_id) VALUES (new.id);
                DELETE FROM todo_search_changes WHERE revision <= last_insert_rowid() - 4096;
            END;
            """;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ApplyMigrationV8Async(
        SqliteConnection connection, SqliteTransaction transaction, CancellationToken cancellationToken)
    {
        const string advance = """
            INSERT INTO sync_revisions(scope_key, revision) VALUES('global', 2)
            ON CONFLICT(scope_key) DO UPDATE SET revision = revision + 1;
            """;
        const string writeRoster = """
            INSERT INTO sync_revisions(scope_key, revision)
            SELECT 'roster', revision FROM sync_revisions WHERE scope_key = 'global'
            ON CONFLICT(scope_key) DO UPDATE SET revision = excluded.revision;
            """;
        static string WriteTaskScope(string row) => $"""
            INSERT INTO sync_revisions(scope_key, revision)
            SELECT 'member:' || {row}.assignee_id, revision FROM sync_revisions
            WHERE scope_key = 'global' AND {row}.assignee_id IS NOT NULL
            ON CONFLICT(scope_key) DO UPDATE SET revision = excluded.revision;
            """;
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            CREATE TRIGGER todo_sync_task_insert AFTER INSERT ON todo_items WHEN new.assignee_id IS NOT NULL
            BEGIN {advance} {WriteTaskScope("new")} END;
            CREATE TRIGGER todo_sync_task_delete AFTER DELETE ON todo_items WHEN old.assignee_id IS NOT NULL
            BEGIN {advance} {WriteTaskScope("old")} END;
            CREATE TRIGGER todo_sync_task_update AFTER UPDATE ON todo_items
            WHEN old.assignee_id IS NOT NULL OR new.assignee_id IS NOT NULL
            BEGIN {advance} {WriteTaskScope("old")} {WriteTaskScope("new")} END;
            CREATE TRIGGER todo_sync_member_insert AFTER INSERT ON team_members BEGIN {advance} {writeRoster} END;
            CREATE TRIGGER todo_sync_member_update AFTER UPDATE ON team_members BEGIN {advance} {writeRoster} END;
            CREATE TRIGGER todo_sync_member_delete AFTER DELETE ON team_members BEGIN {advance} {writeRoster} END;
            {advance} {writeRoster}
            """;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task EnsureColumnExistsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string tableName,
        string columnName,
        string columnDef,
        CancellationToken cancellationToken)
    {
        var existingColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using (var pragmaCmd = connection.CreateCommand())
        {
            pragmaCmd.Transaction = transaction;
            pragmaCmd.CommandText = $"PRAGMA table_info({tableName});";
            await using var reader = await pragmaCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                existingColumns.Add(reader.GetString(1));
            }
        }

        if (existingColumns.Contains(columnName))
        {
            return;
        }

        await using var alterCmd = connection.CreateCommand();
        alterCmd.Transaction = transaction;
        alterCmd.CommandText = $"ALTER TABLE {tableName} ADD COLUMN {columnName} {columnDef};";
        await alterCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ApplyPerConnectionPragmasAsync(
        SqliteConnection connection,
        bool isInMemory,
        CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = isInMemory
            ? "PRAGMA foreign_keys = ON;"
            : "PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000;";
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
