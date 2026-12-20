using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace TodoAgent.Infrastructure.Persistence;

/// <summary>
/// Declarative SQLite schema definition and transactional migrations for <see cref="SqliteConnectionContext"/>.
/// Fresh databases initialize directly to <see cref="CurrentVersion"/> in a single transaction;
/// older databases upgrade incrementally through the remaining steps.
/// </summary>
internal static class SqliteSchema
{
    public const int CurrentVersion = 9;

    private const string CoreTablesSql = """
        CREATE TABLE IF NOT EXISTS todo_items (
            id TEXT PRIMARY KEY NOT NULL,
            title TEXT NOT NULL,
            title_key TEXT NULL,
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
            assigned_by_name TEXT NULL,
            sequential_checklist INTEGER NOT NULL DEFAULT 0,
            inbox_confirmed INTEGER NOT NULL DEFAULT 0
        );

        CREATE INDEX IF NOT EXISTS idx_todo_items_status_due_date ON todo_items (status, due_date);
        CREATE INDEX IF NOT EXISTS idx_todo_items_updated_at ON todo_items (updated_at);
        CREATE INDEX IF NOT EXISTS idx_todo_items_assignee_id ON todo_items (assignee_id);
        CREATE INDEX IF NOT EXISTS idx_todo_items_active_title_key ON todo_items (title_key) WHERE status IN (0, 1);

        CREATE TABLE IF NOT EXISTS todo_subtasks (
            id TEXT PRIMARY KEY NOT NULL,
            task_id TEXT NOT NULL,
            title TEXT NOT NULL,
            is_completed INTEGER NOT NULL DEFAULT 0,
            sort_order INTEGER NOT NULL DEFAULT 0,
            FOREIGN KEY (task_id) REFERENCES todo_items(id) ON DELETE CASCADE
        );
        CREATE INDEX IF NOT EXISTS idx_todo_subtasks_task_id ON todo_subtasks (task_id, sort_order);

        CREATE TABLE IF NOT EXISTS todo_tags (
            task_id TEXT NOT NULL,
            tag_lower TEXT NOT NULL,
            PRIMARY KEY (task_id, tag_lower),
            FOREIGN KEY (task_id) REFERENCES todo_items(id) ON DELETE CASCADE
        );
        CREATE INDEX IF NOT EXISTS idx_todo_tags_tag_lower ON todo_tags (tag_lower);

        CREATE TABLE IF NOT EXISTS todo_embeddings (
            task_id TEXT NOT NULL,
            model TEXT NOT NULL,
            content_hash TEXT NOT NULL,
            dimensions INTEGER NOT NULL,
            vector_blob BLOB NOT NULL,
            updated_at TEXT NOT NULL,
            PRIMARY KEY (task_id, model),
            FOREIGN KEY (task_id) REFERENCES todo_items(id) ON DELETE CASCADE
        );
        CREATE INDEX IF NOT EXISTS idx_todo_embeddings_model ON todo_embeddings (model);

        CREATE TABLE IF NOT EXISTS agent_runs (
            run_id TEXT PRIMARY KEY NOT NULL,
            status TEXT NOT NULL,
            plan_json TEXT NOT NULL,
            trace_json TEXT NOT NULL,
            updated_at TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS idx_agent_runs_status_updated ON agent_runs (status, updated_at DESC);

        CREATE TABLE IF NOT EXISTS undo_history (
            entry_id TEXT PRIMARY KEY NOT NULL,
            stack_kind TEXT NOT NULL,
            sort_order INTEGER NOT NULL,
            batch_json TEXT NOT NULL,
            created_at TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS idx_undo_history_stack_order ON undo_history (stack_kind, sort_order);

        CREATE TABLE IF NOT EXISTS team_members (
            id TEXT PRIMARY KEY NOT NULL,
            name TEXT NOT NULL,
            role INTEGER NOT NULL DEFAULT 1,
            skills_json TEXT NOT NULL DEFAULT '[]',
            is_active INTEGER NOT NULL DEFAULT 1,
            created_at TEXT NOT NULL
        );
        CREATE UNIQUE INDEX IF NOT EXISTS idx_team_members_name_nocase ON team_members (name COLLATE NOCASE);

        CREATE TABLE IF NOT EXISTS team_sync_sessions (
            member_id TEXT PRIMARY KEY NOT NULL,
            device_credential_hash TEXT NOT NULL,
            session_token_hash TEXT NOT NULL,
            updated_at TEXT NOT NULL,
            expires_at TEXT NULL,
            FOREIGN KEY (member_id) REFERENCES team_members(id) ON DELETE CASCADE
        );
        CREATE INDEX IF NOT EXISTS idx_team_sync_sessions_token_hash ON team_sync_sessions (session_token_hash);

        CREATE TABLE IF NOT EXISTS sync_revisions (
            scope_key TEXT PRIMARY KEY NOT NULL,
            revision INTEGER NOT NULL
        );
        INSERT OR IGNORE INTO sync_revisions (scope_key, revision) VALUES ('global', 1);
        INSERT OR IGNORE INTO sync_revisions (scope_key, revision) VALUES ('roster', 1);

        CREATE VIRTUAL TABLE IF NOT EXISTS todo_items_fts USING fts5(
            title, notes, tags_text,
            content='todo_items', content_rowid='rowid', tokenize='trigram'
        );

        CREATE VIRTUAL TABLE IF NOT EXISTS todo_items_fts_bigrams USING fts5(
            task_id UNINDEXED, title_tokens, notes_tokens, tags_tokens,
            tokenize='unicode61'
        );
        """;

    private const string CoreTriggersSql = """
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

        CREATE TRIGGER IF NOT EXISTS todo_items_invalidate_title_key
        AFTER UPDATE OF title ON todo_items
        WHEN old.title <> new.title AND old.title_key IS new.title_key
        BEGIN
            UPDATE todo_items SET title_key = NULL WHERE id = new.id;
        END;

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

    private const string SearchChangeLogSql = """
        CREATE TABLE IF NOT EXISTS todo_search_changes (
            revision INTEGER PRIMARY KEY AUTOINCREMENT,
            task_id TEXT NOT NULL
        );

        CREATE TRIGGER IF NOT EXISTS todo_search_items_insert AFTER INSERT ON todo_items BEGIN
            INSERT INTO todo_search_changes(task_id) VALUES (new.id);
            DELETE FROM todo_search_changes WHERE revision <= last_insert_rowid() - 4096;
        END;

        CREATE TRIGGER IF NOT EXISTS todo_search_items_delete AFTER DELETE ON todo_items BEGIN
            INSERT INTO todo_search_changes(task_id) VALUES (old.id);
            DELETE FROM todo_search_changes WHERE revision <= last_insert_rowid() - 4096;
        END;

        CREATE TRIGGER IF NOT EXISTS todo_search_items_update AFTER UPDATE OF title, notes, tags_text, status ON todo_items
        WHEN old.title <> new.title OR old.notes <> new.notes OR old.tags_text <> new.tags_text OR old.status <> new.status
        BEGIN
            INSERT INTO todo_search_changes(task_id) VALUES (new.id);
            DELETE FROM todo_search_changes WHERE revision <= last_insert_rowid() - 4096;
        END;
        """;

    private static string BuildSyncRevisionTriggersSql()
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

        return $"""
            CREATE TRIGGER IF NOT EXISTS todo_sync_task_insert AFTER INSERT ON todo_items WHEN new.assignee_id IS NOT NULL
            BEGIN {advance} {WriteTaskScope("new")} END;
            CREATE TRIGGER IF NOT EXISTS todo_sync_task_delete AFTER DELETE ON todo_items WHEN old.assignee_id IS NOT NULL
            BEGIN {advance} {WriteTaskScope("old")} END;
            CREATE TRIGGER IF NOT EXISTS todo_sync_task_update AFTER UPDATE ON todo_items
            WHEN old.assignee_id IS NOT NULL OR new.assignee_id IS NOT NULL
            BEGIN {advance} {WriteTaskScope("old")} {WriteTaskScope("new")} END;
            CREATE TRIGGER IF NOT EXISTS todo_sync_member_insert AFTER INSERT ON team_members BEGIN {advance} {writeRoster} END;
            CREATE TRIGGER IF NOT EXISTS todo_sync_member_update AFTER UPDATE ON team_members BEGIN {advance} {writeRoster} END;
            CREATE TRIGGER IF NOT EXISTS todo_sync_member_delete AFTER DELETE ON team_members BEGIN {advance} {writeRoster} END;
            """;
    }

    public static async Task EnsureLatestAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        var currentVersion = await GetUserVersionAsync(connection, cancellationToken).ConfigureAwait(false);
        if (currentVersion >= CurrentVersion)
        {
            return;
        }

        await using var transaction = SqliteConnectionContext.BeginImmediateTransaction(connection);
        try
        {
            // Early releases stored tasks without setting PRAGMA user_version.
            if (currentVersion == 0 && !await TableExistsAsync(connection, transaction, "todo_items", cancellationToken).ConfigureAwait(false))
            {
                await ExecuteSqlAsync(
                    connection,
                    transaction,
                    $"{CoreTablesSql}\n{CoreTriggersSql}\n{SearchChangeLogSql}\n{BuildSyncRevisionTriggersSql()}",
                    cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await UpgradeExistingDatabaseAsync(connection, transaction, currentVersion, cancellationToken)
                    .ConfigureAwait(false);
            }

            await ExecuteSqlAsync(connection, transaction, $"PRAGMA user_version = {CurrentVersion};", cancellationToken)
                .ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    private static async Task UpgradeExistingDatabaseAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        int fromVersion,
        CancellationToken cancellationToken)
    {
        if (fromVersion < 2 && await TableExistsAsync(connection, transaction, "team_sync_sessions", cancellationToken).ConfigureAwait(false))
        {
            await EnsureColumnExistsAsync(connection, transaction, "team_sync_sessions", "expires_at", "TEXT NULL", cancellationToken)
                .ConfigureAwait(false);
        }

        if (fromVersion < 4 && await TableExistsAsync(connection, transaction, "todo_embeddings", cancellationToken).ConfigureAwait(false))
        {
            await ExecuteSqlAsync(connection, transaction, """
                CREATE TABLE todo_embeddings_new (
                    task_id TEXT NOT NULL, model TEXT NOT NULL, content_hash TEXT NOT NULL,
                    dimensions INTEGER NOT NULL, vector_blob BLOB NOT NULL, updated_at TEXT NOT NULL,
                    PRIMARY KEY (task_id, model),
                    FOREIGN KEY (task_id) REFERENCES todo_items(id) ON DELETE CASCADE
                );
                INSERT OR REPLACE INTO todo_embeddings_new SELECT task_id, model, content_hash, dimensions, vector_blob, updated_at FROM todo_embeddings;
                DROP TABLE todo_embeddings;
                ALTER TABLE todo_embeddings_new RENAME TO todo_embeddings;
                """, cancellationToken).ConfigureAwait(false);
        }

        if (fromVersion == 0)
        {
            foreach (var column in new[] { "assignee_id", "assignee_name", "assigned_by_id", "assigned_by_name" })
            {
                await EnsureColumnExistsAsync(connection, transaction, "todo_items", column, "TEXT NULL", cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        if (fromVersion < 6)
        {
            await EnsureColumnExistsAsync(connection, transaction, "todo_items", "title_key", "TEXT NULL", cancellationToken)
                .ConfigureAwait(false);
        }

        if (fromVersion < 9)
        {
            foreach (var column in new[] { "sequential_checklist", "inbox_confirmed" })
            {
                await EnsureColumnExistsAsync(connection, transaction, "todo_items", column, "INTEGER NOT NULL DEFAULT 0", cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        await ExecuteSqlAsync(
            connection,
            transaction,
            $"{CoreTablesSql}\n{CoreTriggersSql}\n{SearchChangeLogSql}\n{BuildSyncRevisionTriggersSql()}",
            cancellationToken).ConfigureAwait(false);

        if (fromVersion == 0)
        {
            // The update trigger deletes the old FTS entry during title key backfill.
            // Unversioned databases may not have had an index for existing rows.
            await ExecuteSqlAsync(connection, transaction, "INSERT INTO todo_items_fts(todo_items_fts) VALUES ('rebuild');", cancellationToken)
                .ConfigureAwait(false);
        }

        if (fromVersion < 6)
        {
            connection.CreateFunction<string, string>("todoagent_title_key", SqliteTaskRows.NormalizeTitleKey, isDeterministic: true);
            await ExecuteSqlAsync(connection, transaction, "UPDATE todo_items SET title_key = todoagent_title_key(title) WHERE title_key IS NULL;", cancellationToken)
                .ConfigureAwait(false);
        }

        if (fromVersion < 5)
        {
            await BackfillTagsAndBigramsAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task BackfillTagsAndBigramsAsync(
        SqliteConnection connection, SqliteTransaction transaction, CancellationToken cancellationToken)
    {
        var rows = new List<(string Id, string Title, string Notes, string TagsJson)>();
        await using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = transaction;
            cmd.CommandText = "SELECT id, title, notes, tags_json FROM todo_items";
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)));
            }
        }

        foreach (var row in rows)
        {
            var tags = JsonSerializer.Deserialize<List<string>>(row.TagsJson) ?? [];
            await SqliteTaskIndex.SyncNormalizedTagsAndBigramsAsync(
                connection, transaction, row.Id, row.Title, row.Notes, tags, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<int> GetUserVersionAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "PRAGMA user_version;";
        var result = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return Convert.ToInt32(result, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<bool> TableExistsAsync(
        SqliteConnection connection, SqliteTransaction transaction, string tableName, CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "SELECT EXISTS (SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = @name)";
        cmd.Parameters.AddWithValue("@name", tableName);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture) != 0;
    }

    private static async Task EnsureColumnExistsAsync(
        SqliteConnection connection, SqliteTransaction transaction, string tableName, string columnName, string columnDef,
        CancellationToken cancellationToken)
    {
        await using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = transaction;
            cmd.CommandText = $"PRAGMA table_info({tableName});";
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (string.Equals(reader.GetString(1), columnName, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }
        }

        await ExecuteSqlAsync(connection, transaction, $"ALTER TABLE {tableName} ADD COLUMN {columnName} {columnDef};", cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task ExecuteSqlAsync(
        SqliteConnection connection, SqliteTransaction transaction, string sql, CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
