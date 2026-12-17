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
    public const int CurrentSchemaVersion = 4;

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
                await ApplyMigrationV1Async(connection, cancellationToken).ConfigureAwait(false);
                await SetUserVersionAsync(connection, 1, cancellationToken).ConfigureAwait(false);
                currentVersion = 1;
            }

            if (currentVersion < 2)
            {
                await ApplyMigrationV2Async(connection, cancellationToken).ConfigureAwait(false);
                await SetUserVersionAsync(connection, 2, cancellationToken).ConfigureAwait(false);
                currentVersion = 2;
            }

            if (currentVersion < 3)
            {
                await ApplyMigrationV3Async(connection, cancellationToken).ConfigureAwait(false);
                await SetUserVersionAsync(connection, 3, cancellationToken).ConfigureAwait(false);
                currentVersion = 3;
            }

            if (currentVersion < 4)
            {
                await ApplyMigrationV4Async(connection, cancellationToken).ConfigureAwait(false);
                await SetUserVersionAsync(connection, 4, cancellationToken).ConfigureAwait(false);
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

    private static async Task SetUserVersionAsync(
        SqliteConnection connection,
        int version,
        CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"PRAGMA user_version = {version};";
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ApplyMigrationV1Async(SqliteConnection connection, CancellationToken cancellationToken)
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
            cmd.CommandText = schemaSql;
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await EnsureColumnExistsAsync(connection, "todo_items", "assignee_id", "TEXT NULL", cancellationToken).ConfigureAwait(false);
        await EnsureColumnExistsAsync(connection, "todo_items", "assignee_name", "TEXT NULL", cancellationToken).ConfigureAwait(false);
        await EnsureColumnExistsAsync(connection, "todo_items", "assigned_by_id", "TEXT NULL", cancellationToken).ConfigureAwait(false);
        await EnsureColumnExistsAsync(connection, "todo_items", "assigned_by_name", "TEXT NULL", cancellationToken).ConfigureAwait(false);

        await using var idxCmd = connection.CreateCommand();
        idxCmd.CommandText = "CREATE INDEX IF NOT EXISTS idx_todo_items_assignee_id ON todo_items (assignee_id);";
        await idxCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ApplyMigrationV2Async(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await EnsureColumnExistsAsync(connection, "team_sync_sessions", "expires_at", "TEXT NULL", cancellationToken)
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
        cmd.CommandText = v2Sql;
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ApplyMigrationV3Async(SqliteConnection connection, CancellationToken cancellationToken)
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
        cmd.CommandText = v3Sql;
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ApplyMigrationV4Async(SqliteConnection connection, CancellationToken cancellationToken)
    {
        // Upgrade todo_embeddings to composite primary key (task_id, model) so multiple embedding models coexist cleanly.
        await using var transaction = BeginImmediateTransaction(connection);
        try
        {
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

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    private static async Task EnsureColumnExistsAsync(
        SqliteConnection connection,
        string tableName,
        string columnName,
        string columnDef,
        CancellationToken cancellationToken)
    {
        var existingColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using (var pragmaCmd = connection.CreateCommand())
        {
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
