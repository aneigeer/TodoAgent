using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Serilog;
using TodoAgent.Domain.Abstractions;
using TodoAgent.Domain.Agent;
using TodoAgent.Domain.Models;
using TodoAgent.Domain.Team;
using TodoAgent.Domain.Undo;
using TodoAgent.Domain.Validation;

namespace TodoAgent.Infrastructure.Persistence;

/// <summary>
/// SQLite + FTS5 (trigram) implementation of <see cref="ITodoRepository"/> with transactional batch execution,
/// automatic non-destructive schema migration, and team delegation storage.
/// </summary>
public sealed class SqliteTodoRepository : ITodoRepository, IDisposable
{
    private const string IsoDateFormat = "yyyy-MM-dd";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private const string SelectItemColumns = """
        id, title, notes, status, priority, due_date, tags_json,
        created_at, updated_at, completed_at,
        assignee_id, assignee_name, assigned_by_id, assigned_by_name
        """;

    private const string SelectAliasedItemColumns = """
        t.id, t.title, t.notes, t.status, t.priority, t.due_date, t.tags_json,
        t.created_at, t.updated_at, t.completed_at,
        t.assignee_id, t.assignee_name, t.assigned_by_id, t.assigned_by_name
        """;

    private readonly string _connectionString;
    private readonly bool _isInMemory;
    private readonly ILogger? _logger;
    private readonly SemaphoreSlim _memoryConnectionGate = new(1, 1);
    private SqliteConnection? _sharedMemoryConnection;

    public SqliteTodoRepository(string connectionString, ILogger? logger = null)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new ArgumentException("Connection string cannot be empty.", nameof(connectionString));
        }

        _connectionString = connectionString;
        _isInMemory = connectionString.Contains(":memory:", StringComparison.OrdinalIgnoreCase);
        _logger = logger;
    }

    public static SqliteTodoRepository FromDatabasePath(string databasePath, ILogger? logger = null)
    {
        if (string.IsNullOrWhiteSpace(databasePath))
        {
            throw new ArgumentException("Database path cannot be empty.", nameof(databasePath));
        }

        var directory = Path.GetDirectoryName(databasePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Default,
        };

        return new SqliteTodoRepository(builder.ToString(), logger);
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await ExecuteWithConnectionAsync(async connection =>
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

    public async Task<TodoItem?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        return await ExecuteWithConnectionAsync(async connection =>
            await GetByIdInternalAsync(connection, transaction: null, id, cancellationToken).ConfigureAwait(false),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<TodoItem>> GetByIdsAsync(
        IEnumerable<Guid> ids,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var distinctIds = ids.Where(id => id != Guid.Empty).Distinct().ToList();
        if (distinctIds.Count == 0)
        {
            return [];
        }

        return await ExecuteWithConnectionAsync(async connection =>
        {
            await using var cmd = connection.CreateCommand();
            var placeholders = new List<string>(distinctIds.Count);
            for (var i = 0; i < distinctIds.Count; i++)
            {
                var paramName = $"@id{i}";
                placeholders.Add(paramName);
                cmd.Parameters.AddWithValue(paramName, distinctIds[i].ToString("D"));
            }

            cmd.CommandText = $"""
                SELECT {SelectItemColumns}
                FROM todo_items
                WHERE id IN ({string.Join(", ", placeholders)})
                """;

            var rows = await ReadTodoRowsAsync(cmd, cancellationToken).ConfigureAwait(false);
            return await HydrateItemsAsync(connection, transaction: null, rows, cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<TodoItem>> ListAllTasksAsync(CancellationToken cancellationToken = default)
    {
        return await ExecuteWithConnectionAsync(async connection =>
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = $"""
                SELECT {SelectAliasedItemColumns}
                FROM todo_items t
                ORDER BY t.updated_at DESC
                """;
            var rows = await ReadTodoRowsAsync(cmd, cancellationToken).ConfigureAwait(false);
            return await HydrateItemsAsync(connection, transaction: null, rows, cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<TodoItem>> QueryAsync(
        TodoQuery query,
        DateOnly today,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var sw = Stopwatch.StartNew();

        var items = await ExecuteWithConnectionAsync(async connection =>
        {
            await using var cmd = connection.CreateCommand();
            var whereClauses = new List<string>();
            var todayIso = FormatDateOnly(today);

            switch (query.View)
            {
                case TodoViewFilter.Inbox:
                    whereClauses.Add("t.status IN (0, 1)");
                    break;
                case TodoViewFilter.Today:
                    whereClauses.Add("t.status IN (0, 1) AND t.due_date = @today");
                    cmd.Parameters.AddWithValue("@today", todayIso);
                    break;
                case TodoViewFilter.Overdue:
                    whereClauses.Add("t.status IN (0, 1) AND t.due_date IS NOT NULL AND t.due_date < @today");
                    cmd.Parameters.AddWithValue("@today", todayIso);
                    break;
                case TodoViewFilter.Completed:
                    whereClauses.Add("t.status = 2");
                    break;
                case TodoViewFilter.All:
                    whereClauses.Add("t.status != 3");
                    break;
                case TodoViewFilter.Archived:
                    whereClauses.Add("t.status = 3");
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(query), query.View, "Unsupported view filter.");
            }

            if (query.Priority is { } priority)
            {
                whereClauses.Add("t.priority = @priority");
                cmd.Parameters.AddWithValue("@priority", (int)priority);
            }

            if (query.AssigneeId is { } assigneeId)
            {
                whereClauses.Add(query.IncludeUnassigned
                    ? "(t.assignee_id = @assigneeId OR t.assignee_id IS NULL)"
                    : "t.assignee_id = @assigneeId");
                cmd.Parameters.AddWithValue("@assigneeId", assigneeId.ToString("D"));
            }

            if (!string.IsNullOrWhiteSpace(query.Tag))
            {
                whereClauses.Add("LOWER(' ' || t.tags_text || ' ') LIKE LOWER(@tagPattern) ESCAPE '\\'");
                cmd.Parameters.AddWithValue("@tagPattern", $"% {EscapeLikePattern(query.Tag)} %");
            }

            AppendSearchClause(cmd, whereClauses, query.SearchText);

            var whereSql = whereClauses.Count == 0 ? string.Empty : $"WHERE {string.Join(" AND ", whereClauses)}";
            cmd.CommandText = $"""
                SELECT {SelectAliasedItemColumns}
                FROM todo_items t
                {whereSql}
                ORDER BY
                    CASE WHEN t.status IN (0, 1) THEN 0 ELSE 1 END ASC,
                    t.priority DESC,
                    CASE WHEN t.due_date IS NULL THEN 1 ELSE 0 END ASC,
                    t.due_date ASC,
                    t.updated_at DESC
                LIMIT @limit
                """;
            cmd.Parameters.AddWithValue("@limit", query.Limit);

            var rows = await ReadTodoRowsAsync(cmd, cancellationToken).ConfigureAwait(false);
            return await HydrateItemsAsync(connection, transaction: null, rows, cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);

        sw.Stop();
        _logger?.Debug(
            "SQLite QueryAsync View={View} Search={Search} Assignee={Assignee} Returned={Count} ElapsedMs={ElapsedMs}",
            query.View,
            query.SearchText ?? string.Empty,
            query.AssigneeId?.ToString("D") ?? "*",
            items.Count,
            sw.ElapsedMilliseconds);

        return items;
    }

    public async Task<IReadOnlyList<TodoItem>> SearchAsync(
        string searchText,
        int limit = 50,
        bool includeArchived = false,
        CancellationToken cancellationToken = default)
    {
        var validatedLimit = DomainRules.ValidateQueryLimit(limit);
        var normalized = string.IsNullOrWhiteSpace(searchText) ? null : searchText.Trim();

        return await ExecuteWithConnectionAsync(async connection =>
        {
            await using var cmd = connection.CreateCommand();
            var whereClauses = new List<string>();

            if (!includeArchived)
            {
                whereClauses.Add("t.status != 3");
            }

            AppendSearchClause(cmd, whereClauses, normalized);

            var whereSql = whereClauses.Count == 0 ? string.Empty : $"WHERE {string.Join(" AND ", whereClauses)}";
            cmd.CommandText = $"""
                SELECT {SelectAliasedItemColumns}
                FROM todo_items t
                {whereSql}
                ORDER BY
                    CASE WHEN t.status IN (0, 1) THEN 0 ELSE 1 END ASC,
                    t.priority DESC,
                    t.updated_at DESC
                LIMIT @limit
                """;
            cmd.Parameters.AddWithValue("@limit", validatedLimit);

            var rows = await ReadTodoRowsAsync(cmd, cancellationToken).ConfigureAwait(false);
            return await HydrateItemsAsync(connection, transaction: null, rows, cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<TodoItem>> ListOverdueAsync(
        DateOnly today,
        int limit = 50,
        CancellationToken cancellationToken = default)
    {
        var query = new TodoQuery(view: TodoViewFilter.Overdue, limit: limit);
        return QueryAsync(query, today, cancellationToken);
    }

    public async Task<WorkloadSummary> GetWorkloadSummaryAsync(
        DateOnly today,
        Guid? assigneeId = null,
        CancellationToken cancellationToken = default, bool includeUnassigned = false)
    {
        var todayIso = FormatDateOnly(today);

        return await ExecuteWithConnectionAsync(async connection =>
        {
            await using var cmd = connection.CreateCommand();
            var whereSql = assigneeId is { } aid && aid != Guid.Empty
                ? includeUnassigned
                    ? "WHERE assignee_id = @assigneeId OR assignee_id IS NULL"
                    : "WHERE assignee_id = @assigneeId"
                : string.Empty;

            cmd.CommandText = $"""
                SELECT
                    SUM(CASE WHEN status = 0 THEN 1 ELSE 0 END) AS pending_count,
                    SUM(CASE WHEN status = 1 THEN 1 ELSE 0 END) AS in_progress_count,
                    SUM(CASE WHEN status IN (0, 1) AND due_date = @today THEN 1 ELSE 0 END) AS due_today_count,
                    SUM(CASE WHEN status IN (0, 1) AND due_date IS NOT NULL AND due_date < @today THEN 1 ELSE 0 END) AS overdue_count,
                    SUM(CASE WHEN status = 2 THEN 1 ELSE 0 END) AS completed_count,
                    SUM(CASE WHEN status = 3 THEN 1 ELSE 0 END) AS archived_count,
                    SUM(CASE WHEN status IN (0, 1) AND priority = 0 THEN 1 ELSE 0 END) AS low_count,
                    SUM(CASE WHEN status IN (0, 1) AND priority = 1 THEN 1 ELSE 0 END) AS medium_count,
                    SUM(CASE WHEN status IN (0, 1) AND priority = 2 THEN 1 ELSE 0 END) AS high_count,
                    SUM(CASE WHEN status IN (0, 1) AND priority = 3 THEN 1 ELSE 0 END) AS urgent_count
                FROM todo_items
                {whereSql}
                """;
            cmd.Parameters.AddWithValue("@today", todayIso);
            if (assigneeId is { } validAid && validAid != Guid.Empty)
            {
                cmd.Parameters.AddWithValue("@assigneeId", validAid.ToString("D"));
            }

            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return EmptySummary(today);
            }

            static int ReadInt(SqliteDataReader r, int ordinal) => r.IsDBNull(ordinal) ? 0 : r.GetInt32(ordinal);

            var pending = ReadInt(reader, 0);
            var inProgress = ReadInt(reader, 1);
            var dueToday = ReadInt(reader, 2);
            var overdue = ReadInt(reader, 3);
            var completed = ReadInt(reader, 4);
            var archived = ReadInt(reader, 5);
            var low = ReadInt(reader, 6);
            var medium = ReadInt(reader, 7);
            var high = ReadInt(reader, 8);
            var urgent = ReadInt(reader, 9);

            var byPriority = new Dictionary<TodoPriority, int>
            {
                [TodoPriority.Low] = low,
                [TodoPriority.Medium] = medium,
                [TodoPriority.High] = high,
                [TodoPriority.Urgent] = urgent,
            };

            return new WorkloadSummary(
                AsOfDate: today,
                TotalActiveCount: pending + inProgress,
                PendingCount: pending,
                InProgressCount: inProgress,
                DueTodayCount: dueToday,
                OverdueCount: overdue,
                CompletedCount: completed,
                ArchivedCount: archived,
                HighOrUrgentActiveCount: high + urgent,
                ActiveByPriority: byPriority);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<TeamMember>> ListTeamMembersAsync(
        bool activeOnly = true,
        CancellationToken cancellationToken = default)
    {
        return await ExecuteWithConnectionAsync(async connection =>
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = activeOnly
                ? "SELECT id, name, role, skills_json, is_active, created_at FROM team_members WHERE is_active = 1 ORDER BY role ASC, name ASC"
                : "SELECT id, name, role, skills_json, is_active, created_at FROM team_members ORDER BY role ASC, name ASC";

            var members = new List<TeamMember>();
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                members.Add(ReadTeamMember(reader));
            }

            return (IReadOnlyList<TeamMember>)members;
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<TeamMember?> GetTeamMemberByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        if (id == Guid.Empty)
        {
            return null;
        }

        return await ExecuteWithConnectionAsync(async connection =>
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT id, name, role, skills_json, is_active, created_at FROM team_members WHERE id = @id";
            cmd.Parameters.AddWithValue("@id", id.ToString("D"));
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
                ? ReadTeamMember(reader)
                : null;
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<TeamMemberWorkload>> GetTeamWorkloadAsync(
        DateOnly today,
        CancellationToken cancellationToken = default)
    {
        var todayIso = FormatDateOnly(today);

        return await ExecuteWithConnectionAsync(async connection =>
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                SELECT
                    m.id,
                    m.name,
                    m.role,
                    m.skills_json,
                    SUM(CASE WHEN t.status IN (0, 1) THEN 1 ELSE 0 END) AS active_count,
                    SUM(CASE WHEN t.status IN (0, 1) AND t.due_date IS NOT NULL AND t.due_date < @today THEN 1 ELSE 0 END) AS overdue_count,
                    SUM(CASE WHEN t.status IN (0, 1) AND t.priority IN (2, 3) THEN 1 ELSE 0 END) AS high_urgent_count,
                    SUM(CASE WHEN t.status = 2 THEN 1 ELSE 0 END) AS completed_count
                FROM team_members m
                LEFT JOIN todo_items t ON t.assignee_id = m.id
                WHERE m.is_active = 1
                GROUP BY m.id, m.name, m.role, m.skills_json
                ORDER BY m.role ASC, active_count ASC, m.name ASC
                """;
            cmd.Parameters.AddWithValue("@today", todayIso);

            var result = new List<TeamMemberWorkload>();
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var id = Guid.Parse(reader.GetString(0));
                var name = reader.GetString(1);
                var role = (TeamRole)reader.GetInt32(2);
                var skills = JsonSerializer.Deserialize<List<string>>(reader.GetString(3), JsonOptions) ?? [];
                var active = reader.IsDBNull(4) ? 0 : reader.GetInt32(4);
                var overdue = reader.IsDBNull(5) ? 0 : reader.GetInt32(5);
                var highUrgent = reader.IsDBNull(6) ? 0 : reader.GetInt32(6);
                var completed = reader.IsDBNull(7) ? 0 : reader.GetInt32(7);

                result.Add(new TeamMemberWorkload(id, name, role, skills, active, overdue, highUrgent, completed));
            }

            return (IReadOnlyList<TeamMemberWorkload>)result;
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task UpsertTeamMemberAsync(TeamMember member, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(member);

        await ExecuteWithConnectionAsync(async connection =>
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                INSERT INTO team_members (id, name, role, skills_json, is_active, created_at)
                VALUES (@id, @name, @role, @skills_json, @is_active, @created_at)
                ON CONFLICT(id) DO UPDATE SET
                    name = excluded.name,
                    role = excluded.role,
                    skills_json = excluded.skills_json,
                    is_active = excluded.is_active
                """;
            cmd.Parameters.AddWithValue("@id", member.Id.ToString("D"));
            cmd.Parameters.AddWithValue("@name", member.Name);
            cmd.Parameters.AddWithValue("@role", (int)member.Role);
            cmd.Parameters.AddWithValue("@skills_json", JsonSerializer.Serialize(member.Skills, JsonOptions));
            cmd.Parameters.AddWithValue("@is_active", member.IsActive ? 1 : 0);
            cmd.Parameters.AddWithValue("@created_at", member.CreatedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteTeamMemberAsync(Guid id, CancellationToken cancellationToken = default)
    {
        if (id == Guid.Empty)
        {
            return;
        }

        await ExecuteWithConnectionAsync(async connection =>
        {
            await using var transaction = (SqliteTransaction)await connection
                .BeginTransactionAsync(cancellationToken)
                .ConfigureAwait(false);

            try
            {
                await using (var clearCmd = connection.CreateCommand())
                {
                    clearCmd.Transaction = transaction;
                    clearCmd.CommandText = "UPDATE todo_items SET assignee_id = NULL, assignee_name = NULL WHERE assignee_id = @id";
                    clearCmd.Parameters.AddWithValue("@id", id.ToString("D"));
                    await clearCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                await using (var delCmd = connection.CreateCommand())
                {
                    delCmd.Transaction = transaction;
                    delCmd.CommandText = "DELETE FROM team_members WHERE id = @id";
                    delCmd.Parameters.AddWithValue("@id", id.ToString("D"));
                    await delCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                throw;
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task AddAsync(TodoItem item, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);

        await ExecuteWithConnectionAsync(async connection =>
        {
            await using var transaction = (SqliteTransaction)await connection
                .BeginTransactionAsync(cancellationToken)
                .ConfigureAwait(false);

            try
            {
                await InsertItemAsync(connection, transaction, item, cancellationToken).ConfigureAwait(false);
                await ReplaceSubTasksAsync(connection, transaction, item, cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                throw;
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdateAsync(TodoItem item, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);

        await ExecuteWithConnectionAsync(async connection =>
        {
            await using var transaction = (SqliteTransaction)await connection
                .BeginTransactionAsync(cancellationToken)
                .ConfigureAwait(false);

            try
            {
                var rows = await UpdateItemAsync(connection, transaction, item, cancellationToken).ConfigureAwait(false);
                if (rows == 0)
                {
                    throw new DomainException("TASK_NOT_FOUND", $"Task '{item.Id}' was not found.");
                }

                await ReplaceSubTasksAsync(connection, transaction, item, cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                throw;
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task UpsertSnapshotAsync(TodoItem item, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);

        await ExecuteWithConnectionAsync(async connection =>
        {
            await using var transaction = (SqliteTransaction)await connection
                .BeginTransactionAsync(cancellationToken)
                .ConfigureAwait(false);

            try
            {
                var updated = await UpdateItemAsync(connection, transaction, item, cancellationToken).ConfigureAwait(false);
                if (updated == 0)
                {
                    await InsertItemAsync(connection, transaction, item, cancellationToken).ConfigureAwait(false);
                }

                await ReplaceSubTasksAsync(connection, transaction, item, cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                throw;
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<TodoItem?> DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        return await ExecuteWithConnectionAsync(async connection =>
        {
            await using var transaction = (SqliteTransaction)await connection
                .BeginTransactionAsync(cancellationToken)
                .ConfigureAwait(false);

            try
            {
                var existing = await GetByIdInternalAsync(connection, transaction, id, cancellationToken)
                    .ConfigureAwait(false);

                if (existing is null)
                {
                    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                    return null;
                }

                await using var cmd = connection.CreateCommand();
                cmd.Transaction = transaction;
                cmd.CommandText = "DELETE FROM todo_items WHERE id = @id";
                cmd.Parameters.AddWithValue("@id", id.ToString("D"));
                await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return existing;
            }
            catch
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                throw;
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ApplyPlanResult> ApplyPlanAsync(
        AgentActionPlan plan,
        IReadOnlySet<Guid>? selectedActionIds,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var sw = Stopwatch.StartNew();

        var actionsToApply = selectedActionIds is null
            ? plan.Actions
            : plan.Actions.Where(a => selectedActionIds.Contains(a.ActionId)).ToList();

        if (actionsToApply.Count == 0)
        {
            return new ApplyPlanResult(
                plan.PlanId,
                AppliedCount: 0,
                AffectedTaskIds: [],
                UndoBatch: UndoBatch.Create("No actions selected", now));
        }

        var result = await ExecuteWithConnectionAsync(async connection =>
        {
            await using var transaction = (SqliteTransaction)await connection
                .BeginTransactionAsync(cancellationToken)
                .ConfigureAwait(false);

            try
            {
                var preChangeSnapshots = new Dictionary<Guid, TodoItem>();
                var workingItems = new Dictionary<Guid, TodoItem>();
                var createdTaskIds = new List<Guid>();
                var affectedIds = new List<Guid>();

                foreach (var action in actionsToApply)
                {
                    if (action.Type == ProposedActionType.Create)
                    {
                        var created = TodoItem.Create(
                            title: action.Title ?? string.Empty,
                            now: now,
                            notes: action.Notes,
                            priority: action.Priority ?? TodoPriority.Medium,
                            dueDate: action.DueDate,
                            tags: action.Tags,
                            subTaskTitles: action.SubTaskTitles,
                            assigneeId: action.AssigneeId,
                            assigneeName: action.AssigneeNameSnapshot,
                            assignedById: action.AssignedById,
                            assignedByName: action.AssignedByNameSnapshot);

                        await InsertItemAsync(connection, transaction, created, cancellationToken).ConfigureAwait(false);
                        await ReplaceSubTasksAsync(connection, transaction, created, cancellationToken).ConfigureAwait(false);

                        workingItems[created.Id] = created;
                        createdTaskIds.Add(created.Id);
                        affectedIds.Add(created.Id);
                        continue;
                    }

                    if (action.TargetTaskId is not { } targetId || targetId == Guid.Empty)
                    {
                        throw new DomainException("MISSING_TARGET_TASK_ID", $"Action '{action.Type}' requires a TargetTaskId.");
                    }

                    if (!workingItems.TryGetValue(targetId, out var targetItem))
                    {
                        var dbItem = await GetByIdInternalAsync(connection, transaction, targetId, cancellationToken)
                            .ConfigureAwait(false)
                            ?? throw new DomainException("TASK_NOT_FOUND", $"Target task '{targetId}' no longer exists.");

                        if (action.ExpectedUpdatedAt is { } expectedUpdatedAt
                            && dbItem.UpdatedAt != expectedUpdatedAt.ToUniversalTime())
                        {
                            throw new DomainException(
                                "STALE_TASK_CONFLICT",
                                $"Task '{dbItem.Title}' was modified since the plan was generated. Please regenerate the plan.");
                        }

                        preChangeSnapshots[targetId] = dbItem.Clone();
                        targetItem = dbItem;
                        workingItems[targetId] = targetItem;
                    }

                    switch (action.Type)
                    {
                        case ProposedActionType.Update:
                            targetItem.UpdateDetails(
                                now: now,
                                title: action.Title,
                                notes: action.Notes,
                                priority: action.Priority,
                                dueDate: action.DueDate,
                                clearDueDate: action.ClearDueDate,
                                tags: action.Tags);
                            if (action.ClearAssignee)
                            {
                                targetItem.AssignTo(null, null, null, null, now);
                            }
                            else if (action.AssigneeId is { } nextAssignee)
                            {
                                targetItem.AssignTo(
                                    nextAssignee,
                                    action.AssigneeNameSnapshot,
                                    action.AssignedById ?? targetItem.AssignedById,
                                    action.AssignedByNameSnapshot ?? targetItem.AssignedByName,
                                    now);
                            }

                            break;

                        case ProposedActionType.Complete:
                            targetItem.Complete(now);
                            break;

                        case ProposedActionType.Archive:
                            targetItem.Archive(now);
                            break;

                        case ProposedActionType.SplitSubtasks:
                            if (action.SubTaskTitles is null || action.SubTaskTitles.Count == 0)
                            {
                                throw new DomainException(
                                    "SUBTASKS_REQUIRED",
                                    "SplitSubtasks action requires at least one subtask title.");
                            }

                            targetItem.AddSubTasks(action.SubTaskTitles, now);
                            break;

                        default:
                            throw new DomainException("UNSUPPORTED_ACTION_TYPE", $"Unsupported action type '{action.Type}'.");
                    }

                    await UpdateItemAsync(connection, transaction, targetItem, cancellationToken).ConfigureAwait(false);
                    await ReplaceSubTasksAsync(connection, transaction, targetItem, cancellationToken).ConfigureAwait(false);
                    affectedIds.Add(targetId);
                }

                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

                var undoBatch = UndoBatch.Create(
                    description: $"Applied AI plan ({actionsToApply.Count} {(actionsToApply.Count == 1 ? "change" : "changes")})",
                    createdAt: now,
                    previousStates: preChangeSnapshots.Values,
                    createdTaskIds: createdTaskIds);

                return new ApplyPlanResult(
                    plan.PlanId,
                    AppliedCount: actionsToApply.Count,
                    AffectedTaskIds: affectedIds.Distinct().ToList(),
                    UndoBatch: undoBatch);
            }
            catch
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                throw;
            }
        }, cancellationToken).ConfigureAwait(false);

        sw.Stop();
        _logger?.Information(
            "Applied AI plan {PlanId} with {Count} actions in {ElapsedMs}ms",
            plan.PlanId,
            result.AppliedCount,
            sw.ElapsedMilliseconds);

        return result;
    }

    public async Task RestoreUndoBatchAsync(UndoBatch batch, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(batch);
        if (batch.IsEmpty)
        {
            return;
        }

        await ExecuteWithConnectionAsync(async connection =>
        {
            await using var transaction = (SqliteTransaction)await connection
                .BeginTransactionAsync(cancellationToken)
                .ConfigureAwait(false);

            try
            {
                foreach (var createdId in batch.CreatedTaskIds)
                {
                    await using var deleteCmd = connection.CreateCommand();
                    deleteCmd.Transaction = transaction;
                    deleteCmd.CommandText = "DELETE FROM todo_items WHERE id = @id";
                    deleteCmd.Parameters.AddWithValue("@id", createdId.ToString("D"));
                    await deleteCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                foreach (var previousState in batch.PreviousStates)
                {
                    var updated = await UpdateItemAsync(connection, transaction, previousState, cancellationToken)
                        .ConfigureAwait(false);

                    if (updated == 0)
                    {
                        await InsertItemAsync(connection, transaction, previousState, cancellationToken)
                            .ConfigureAwait(false);
                    }

                    await ReplaceSubTasksAsync(connection, transaction, previousState, cancellationToken)
                        .ConfigureAwait(false);
                }

                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                throw;
            }
        }, cancellationToken).ConfigureAwait(false);

        _logger?.Information(
            "Restored UndoBatch {BatchId}: Restored={RestoredCount}, DeletedCreated={DeletedCount}",
            batch.BatchId,
            batch.PreviousStates.Count,
            batch.CreatedTaskIds.Count);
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

    private async Task ExecuteWithConnectionAsync(
        Func<SqliteConnection, Task> action,
        CancellationToken cancellationToken)
    {
        _ = await ExecuteWithConnectionAsync(async connection =>
        {
            await action(connection).ConfigureAwait(false);
            return true;
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<T> ExecuteWithConnectionAsync<T>(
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

    private static async Task<TodoItem?> GetByIdInternalAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        Guid id,
        CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = $"""
            SELECT {SelectItemColumns}
            FROM todo_items
            WHERE id = @id
            """;
        cmd.Parameters.AddWithValue("@id", id.ToString("D"));

        var rows = await ReadTodoRowsAsync(cmd, cancellationToken).ConfigureAwait(false);
        if (rows.Count == 0)
        {
            return null;
        }

        var hydrated = await HydrateItemsAsync(connection, transaction, rows, cancellationToken).ConfigureAwait(false);
        return hydrated[0];
    }

    private static async Task InsertItemAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        TodoItem item,
        CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            INSERT INTO todo_items (
                id, title, notes, status, priority, due_date, tags_json, tags_text,
                created_at, updated_at, completed_at,
                assignee_id, assignee_name, assigned_by_id, assigned_by_name
            ) VALUES (
                @id, @title, @notes, @status, @priority, @due_date, @tags_json, @tags_text,
                @created_at, @updated_at, @completed_at,
                @assignee_id, @assignee_name, @assigned_by_id, @assigned_by_name
            )
            """;

        BindItemParameters(cmd, item);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<int> UpdateItemAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        TodoItem item,
        CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            UPDATE todo_items
            SET
                title = @title,
                notes = @notes,
                status = @status,
                priority = @priority,
                due_date = @due_date,
                tags_json = @tags_json,
                tags_text = @tags_text,
                created_at = @created_at,
                updated_at = @updated_at,
                completed_at = @completed_at,
                assignee_id = @assignee_id,
                assignee_name = @assignee_name,
                assigned_by_id = @assigned_by_id,
                assigned_by_name = @assigned_by_name
            WHERE id = @id
            """;

        BindItemParameters(cmd, item);
        return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ReplaceSubTasksAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        TodoItem item,
        CancellationToken cancellationToken)
    {
        await using (var deleteCmd = connection.CreateCommand())
        {
            deleteCmd.Transaction = transaction;
            deleteCmd.CommandText = "DELETE FROM todo_subtasks WHERE task_id = @task_id";
            deleteCmd.Parameters.AddWithValue("@task_id", item.Id.ToString("D"));
            await deleteCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        foreach (var subTask in item.SubTasks)
        {
            await using var insertCmd = connection.CreateCommand();
            insertCmd.Transaction = transaction;
            insertCmd.CommandText = """
                INSERT INTO todo_subtasks (id, task_id, title, is_completed, sort_order)
                VALUES (@id, @task_id, @title, @is_completed, @sort_order)
                """;
            insertCmd.Parameters.AddWithValue("@id", subTask.Id.ToString("D"));
            insertCmd.Parameters.AddWithValue("@task_id", item.Id.ToString("D"));
            insertCmd.Parameters.AddWithValue("@title", subTask.Title);
            insertCmd.Parameters.AddWithValue("@is_completed", subTask.IsCompleted ? 1 : 0);
            insertCmd.Parameters.AddWithValue("@sort_order", subTask.SortOrder);
            await insertCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static void BindItemParameters(SqliteCommand cmd, TodoItem item)
    {
        var tagsJson = JsonSerializer.Serialize(item.Tags, JsonOptions);
        var tagsText = string.Join(' ', item.Tags);

        cmd.Parameters.AddWithValue("@id", item.Id.ToString("D"));
        cmd.Parameters.AddWithValue("@title", item.Title);
        cmd.Parameters.AddWithValue("@notes", item.Notes);
        cmd.Parameters.AddWithValue("@status", (int)item.Status);
        cmd.Parameters.AddWithValue("@priority", (int)item.Priority);
        cmd.Parameters.AddWithValue("@due_date", item.DueDate is { } d ? FormatDateOnly(d) : DBNull.Value);
        cmd.Parameters.AddWithValue("@tags_json", tagsJson);
        cmd.Parameters.AddWithValue("@tags_text", tagsText);
        cmd.Parameters.AddWithValue("@created_at", item.CreatedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("@updated_at", item.UpdatedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue(
            "@completed_at",
            item.CompletedAt is { } completed
                ? completed.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)
                : DBNull.Value);
        cmd.Parameters.AddWithValue("@assignee_id", item.AssigneeId is { } aid ? aid.ToString("D") : DBNull.Value);
        cmd.Parameters.AddWithValue("@assignee_name", item.AssigneeName ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("@assigned_by_id", item.AssignedById is { } abid ? abid.ToString("D") : DBNull.Value);
        cmd.Parameters.AddWithValue("@assigned_by_name", item.AssignedByName ?? (object)DBNull.Value);
    }

    private static void AppendSearchClause(SqliteCommand cmd, List<string> whereClauses, string? searchText)
    {
        if (string.IsNullOrWhiteSpace(searchText))
        {
            return;
        }

        var tokens = searchText
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (tokens.Length == 0)
        {
            return;
        }

        var canUseFtsTrigram = tokens.All(token => token.Length >= 3);
        if (canUseFtsTrigram)
        {
            var ftsBuilder = new StringBuilder();
            for (var i = 0; i < tokens.Length; i++)
            {
                if (i > 0)
                {
                    ftsBuilder.Append(' ');
                }

                ftsBuilder.Append('"');
                ftsBuilder.Append(tokens[i].Replace("\"", "\"\"", StringComparison.Ordinal));
                ftsBuilder.Append('"');
            }

            whereClauses.Add("t.rowid IN (SELECT rowid FROM todo_items_fts WHERE todo_items_fts MATCH @ftsQuery)");
            cmd.Parameters.AddWithValue("@ftsQuery", ftsBuilder.ToString());
            return;
        }

        for (var i = 0; i < tokens.Length; i++)
        {
            var paramName = $"@likeToken{i}";
            whereClauses.Add(
                $"(LOWER(t.title) LIKE LOWER({paramName}) ESCAPE '\\' " +
                $"OR LOWER(t.notes) LIKE LOWER({paramName}) ESCAPE '\\' " +
                $"OR LOWER(t.tags_text) LIKE LOWER({paramName}) ESCAPE '\\')");
            cmd.Parameters.AddWithValue(paramName, $"%{EscapeLikePattern(tokens[i])}%");
        }
    }

    private static string EscapeLikePattern(string value) => value
        .Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("%", "\\%", StringComparison.Ordinal)
        .Replace("_", "\\_", StringComparison.Ordinal);

    private static async Task<List<TodoRow>> ReadTodoRowsAsync(SqliteCommand cmd, CancellationToken cancellationToken)
    {
        var rows = new List<TodoRow>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(new TodoRow(
                Id: Guid.Parse(reader.GetString(0)),
                Title: reader.GetString(1),
                Notes: reader.GetString(2),
                Status: (TodoStatus)reader.GetInt32(3),
                Priority: (TodoPriority)reader.GetInt32(4),
                DueDate: reader.IsDBNull(5) ? null : DateOnly.ParseExact(reader.GetString(5), IsoDateFormat, CultureInfo.InvariantCulture),
                TagsJson: reader.GetString(6),
                CreatedAt: DateTimeOffset.Parse(reader.GetString(7), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                UpdatedAt: DateTimeOffset.Parse(reader.GetString(8), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                CompletedAt: reader.IsDBNull(9)
                    ? null
                    : DateTimeOffset.Parse(reader.GetString(9), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                AssigneeId: reader.IsDBNull(10) ? null : Guid.Parse(reader.GetString(10)),
                AssigneeName: reader.IsDBNull(11) ? null : reader.GetString(11),
                AssignedById: reader.IsDBNull(12) ? null : Guid.Parse(reader.GetString(12)),
                AssignedByName: reader.IsDBNull(13) ? null : reader.GetString(13)));
        }

        return rows;
    }

    private static TeamMember ReadTeamMember(SqliteDataReader reader)
    {
        var id = Guid.Parse(reader.GetString(0));
        var name = reader.GetString(1);
        var role = (TeamRole)reader.GetInt32(2);
        var skills = JsonSerializer.Deserialize<List<string>>(reader.GetString(3), JsonOptions) ?? [];
        var isActive = reader.GetInt32(4) != 0;
        var createdAt = DateTimeOffset.Parse(reader.GetString(5), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        return TeamMember.Rehydrate(id, name, role, skills, isActive, createdAt);
    }

    private static async Task<IReadOnlyList<TodoItem>> HydrateItemsAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        List<TodoRow> rows,
        CancellationToken cancellationToken)
    {
        if (rows.Count == 0)
        {
            return [];
        }

        var subTasksByTaskId = new Dictionary<Guid, List<SubTaskItem>>(rows.Count);
        await using (var subCmd = connection.CreateCommand())
        {
            subCmd.Transaction = transaction;
            var placeholders = new List<string>(rows.Count);
            for (var i = 0; i < rows.Count; i++)
            {
                var paramName = $"@tid{i}";
                placeholders.Add(paramName);
                subCmd.Parameters.AddWithValue(paramName, rows[i].Id.ToString("D"));
            }

            subCmd.CommandText = $"""
                SELECT id, task_id, title, is_completed, sort_order
                FROM todo_subtasks
                WHERE task_id IN ({string.Join(", ", placeholders)})
                ORDER BY sort_order ASC
                """;

            await using var reader = await subCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var subId = Guid.Parse(reader.GetString(0));
                var taskId = Guid.Parse(reader.GetString(1));
                var title = reader.GetString(2);
                var isCompleted = reader.GetInt32(3) != 0;
                var sortOrder = reader.GetInt32(4);

                if (!subTasksByTaskId.TryGetValue(taskId, out var list))
                {
                    list = [];
                    subTasksByTaskId[taskId] = list;
                }

                list.Add(SubTaskItem.Rehydrate(subId, title, isCompleted, sortOrder));
            }
        }

        var result = new List<TodoItem>(rows.Count);
        foreach (var row in rows)
        {
            var tags = JsonSerializer.Deserialize<List<string>>(row.TagsJson, JsonOptions) ?? [];
            subTasksByTaskId.TryGetValue(row.Id, out var subTasks);

            result.Add(TodoItem.Rehydrate(
                row.Id,
                row.Title,
                row.Notes,
                row.Status,
                row.Priority,
                row.DueDate,
                tags,
                subTasks,
                row.CreatedAt,
                row.UpdatedAt,
                row.CompletedAt,
                row.AssigneeId,
                row.AssigneeName,
                row.AssignedById,
                row.AssignedByName));
        }

        return result;
    }

    private static string FormatDateOnly(DateOnly date) => date.ToString(IsoDateFormat, CultureInfo.InvariantCulture);

    private static WorkloadSummary EmptySummary(DateOnly today) => new(
        AsOfDate: today,
        TotalActiveCount: 0,
        PendingCount: 0,
        InProgressCount: 0,
        DueTodayCount: 0,
        OverdueCount: 0,
        CompletedCount: 0,
        ArchivedCount: 0,
        HighOrUrgentActiveCount: 0,
        ActiveByPriority: new Dictionary<TodoPriority, int>
        {
            [TodoPriority.Low] = 0,
            [TodoPriority.Medium] = 0,
            [TodoPriority.High] = 0,
            [TodoPriority.Urgent] = 0,
        });

    private sealed record TodoRow(
        Guid Id,
        string Title,
        string Notes,
        TodoStatus Status,
        TodoPriority Priority,
        DateOnly? DueDate,
        string TagsJson,
        DateTimeOffset CreatedAt,
        DateTimeOffset UpdatedAt,
        DateTimeOffset? CompletedAt,
        Guid? AssigneeId,
        string? AssigneeName,
        Guid? AssignedById,
        string? AssignedByName);
}
