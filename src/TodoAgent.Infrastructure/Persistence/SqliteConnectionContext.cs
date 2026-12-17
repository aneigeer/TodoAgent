using Microsoft.Data.Sqlite;
using Serilog;

namespace TodoAgent.Infrastructure.Persistence;

/// <summary>
/// Manages SQLite connection lifecycle, in-memory shared connection serialization,
/// WAL/foreign-key pragmas, and idempotent schema initialization &amp; migrations.
/// </summary>
internal sealed class SqliteConnectionContext : IDisposable
{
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

            await EnsureDelegationColumnsMigratedAsync(connection, cancellationToken).ConfigureAwait(false);

            await using (var idxCmd = connection.CreateCommand())
            {
                idxCmd.CommandText = "CREATE INDEX IF NOT EXISTS idx_todo_items_assignee_id ON todo_items (assignee_id);";
                await idxCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }, cancellationToken).ConfigureAwait(false);

        _logger?.Information("SQLite Todo repository initialized (InMemory={IsInMemory})", _isInMemory);
    }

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
                    await ApplyConnectionPragmasAsync(_sharedMemoryConnection, isInMemory: true, cancellationToken)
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
        await ApplyConnectionPragmasAsync(connection, isInMemory: false, cancellationToken).ConfigureAwait(false);
        return await action(connection).ConfigureAwait(false);
    }

    public void Dispose()
    {
        _sharedMemoryConnection?.Dispose();
        _memoryConnectionGate.Dispose();
    }

    private static async Task EnsureDelegationColumnsMigratedAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        var existingColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using (var pragmaCmd = connection.CreateCommand())
        {
            pragmaCmd.CommandText = "PRAGMA table_info(todo_items);";
            await using var reader = await pragmaCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                existingColumns.Add(reader.GetString(1));
            }
        }

        var requiredColumns = new[]
        {
            ("assignee_id", "TEXT NULL"),
            ("assignee_name", "TEXT NULL"),
            ("assigned_by_id", "TEXT NULL"),
            ("assigned_by_name", "TEXT NULL"),
        };

        foreach (var (colName, colDef) in requiredColumns)
        {
            if (existingColumns.Contains(colName))
            {
                continue;
            }

            await using var alterCmd = connection.CreateCommand();
            alterCmd.CommandText = $"ALTER TABLE todo_items ADD COLUMN {colName} {colDef};";
            await alterCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task ApplyConnectionPragmasAsync(
        SqliteConnection connection,
        bool isInMemory,
        CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = isInMemory
            ? "PRAGMA foreign_keys = ON;"
            : "PRAGMA foreign_keys = ON; PRAGMA journal_mode = WAL; PRAGMA busy_timeout = 5000;";
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
