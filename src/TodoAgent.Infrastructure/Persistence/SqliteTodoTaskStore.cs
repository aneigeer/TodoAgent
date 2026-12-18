using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Serilog;
using TodoAgent.Domain.Models;
using TodoAgent.Domain.Validation;

namespace TodoAgent.Infrastructure.Persistence;

/// <summary>
/// Handles task and subtask persistence, FTS5 trigram search, workload aggregation,
/// and low-level transactional row helpers.
/// </summary>
internal sealed class SqliteTodoTaskStore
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

    private readonly SqliteConnectionContext _context;
    private readonly ILogger? _logger;

    public SqliteTodoTaskStore(SqliteConnectionContext context, ILogger? logger = null)
    {
        _context = context;
        _logger = logger;
    }

    public async Task<TodoItem?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        return await _context.ExecuteAsync(
            connection => GetByIdInternalAsync(connection, transaction: null, id, cancellationToken),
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

        return await _context.ExecuteAsync(async connection =>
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
        return await _context.ExecuteAsync(async connection =>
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

        var items = await _context.ExecuteAsync(async connection =>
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
                whereClauses.Add("EXISTS (SELECT 1 FROM todo_tags tt WHERE tt.task_id = t.id AND tt.tag_lower = LOWER(@tagExact))");
                cmd.Parameters.AddWithValue("@tagExact", query.Tag.Trim());
            }

            _ = AppendSearchClause(cmd, whereClauses, query.SearchText, joinMode: SearchJoinMode.Subquery);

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

    public async Task<IReadOnlyList<TodoItem>> ListTasksByAssigneeAsync(
        Guid assigneeId,
        CancellationToken cancellationToken = default)
    {
        if (assigneeId == Guid.Empty)
        {
            return [];
        }

        return await _context.ExecuteAsync(async connection =>
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = $"""
                SELECT {SelectAliasedItemColumns}
                FROM todo_items t
                WHERE t.assignee_id = @assigneeId
                ORDER BY t.updated_at DESC
                """;
            cmd.Parameters.AddWithValue("@assigneeId", assigneeId.ToString("D"));
            var rows = await ReadTodoRowsAsync(cmd, cancellationToken).ConfigureAwait(false);
            return await HydrateItemsAsync(connection, transaction: null, rows, cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public Task<TaskSearchIndexDelta> ReadSearchIndexDeltaAsync(long? previousRevision, CancellationToken cancellationToken) =>
        _context.ExecuteAsync(async connection =>
        {
            await using var transaction = connection.BeginTransaction(deferred: true);
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SELECT COALESCE((SELECT MIN(revision) FROM todo_search_changes), 0), COALESCE((SELECT MAX(revision) FROM todo_search_changes), 0)";
            long firstRevision, revision;
            await using (var bounds = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            {
                await bounds.ReadAsync(cancellationToken).ConfigureAwait(false);
                firstRevision = bounds.GetInt64(0);
                revision = bounds.GetInt64(1);
            }

            if (previousRevision == revision)
            {
                return new TaskSearchIndexDelta(revision, false, []);
            }

            var fullSnapshot = previousRevision is null || previousRevision > revision || previousRevision < firstRevision - 1;
            command.CommandText = fullSnapshot
                ? "SELECT id, title, substr(notes, 1, 1000), tags_text, status FROM todo_items"
                : """
                  SELECT c.task_id, t.title, substr(t.notes, 1, 1000), t.tags_text, t.status
                  FROM (SELECT DISTINCT task_id FROM todo_search_changes WHERE revision > @revision) c
                  LEFT JOIN todo_items t ON t.id = c.task_id
                  """;
            if (!fullSnapshot)
            {
                command.Parameters.AddWithValue("@revision", previousRevision!.Value);
            }

            var changes = new List<TaskSearchIndexHeader>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                changes.Add(new TaskSearchIndexHeader(Guid.Parse(reader.GetString(0)),
                    reader.IsDBNull(1) ? null : reader.GetString(1), reader.IsDBNull(2) ? "" : reader.GetString(2),
                    reader.IsDBNull(3) ? "" : reader.GetString(3),
                    reader.IsDBNull(4) ? TodoStatus.Archived : (TodoStatus)reader.GetInt32(4)));
            }

            return new TaskSearchIndexDelta(revision, fullSnapshot, changes);
        }, cancellationToken);

    internal sealed record TaskSearchIndexDelta(long Revision, bool FullSnapshot, IReadOnlyList<TaskSearchIndexHeader> Changes);

    internal sealed record TaskSearchIndexHeader(Guid Id, string? Title, string Notes, string TagsText, TodoStatus Status);

    public async Task<IReadOnlyList<TodoItem>> ListSearchCandidatesAsync(
        bool includeArchived,
        int maxCount = 500,
        CancellationToken cancellationToken = default)
    {
        var boundedMax = Math.Clamp(maxCount, 1, 5000);
        return await _context.ExecuteAsync(async connection =>
        {
            await using var cmd = connection.CreateCommand();
            var whereSql = includeArchived ? string.Empty : "WHERE t.status != 3";
            cmd.CommandText = $"""
                SELECT {SelectAliasedItemColumns}
                FROM todo_items t
                {whereSql}
                ORDER BY
                    CASE WHEN t.status IN (0, 1) THEN 0 ELSE 1 END ASC,
                    t.updated_at DESC
                LIMIT @limit
                """;
            cmd.Parameters.AddWithValue("@limit", boundedMax);
            var rows = await ReadTodoRowsAsync(cmd, cancellationToken).ConfigureAwait(false);
            return await HydrateItemsAsync(connection, transaction: null, rows, cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<TodoItem>> SearchAsync(
        string searchText,
        int limit = 50,
        bool includeArchived = false,
        CancellationToken cancellationToken = default)
    {
        var validatedLimit = DomainRules.ValidateQueryLimit(limit);
        var normalized = string.IsNullOrWhiteSpace(searchText) ? null : searchText.Trim();

        return await _context.ExecuteAsync(async connection =>
        {
            await using var cmd = connection.CreateCommand();
            var whereClauses = new List<string>();

            if (!includeArchived)
            {
                whereClauses.Add("t.status != 3");
            }

            var searchMode = AppendSearchClause(cmd, whereClauses, normalized, joinMode: SearchJoinMode.DirectJoin);
            var whereSql = whereClauses.Count == 0 ? string.Empty : $"WHERE {string.Join(" AND ", whereClauses)}";

            if (searchMode == SearchExecutionMode.TrigramFts)
            {
                // Rank FTS5 trigram hits using native BM25 with higher weight on title (10.0) and tags (4.0) than notes (2.0).
                cmd.CommandText = $"""
                    SELECT {SelectAliasedItemColumns}
                    FROM todo_items t
                    INNER JOIN todo_items_fts ON todo_items_fts.rowid = t.rowid
                    {whereSql}
                    ORDER BY
                        bm25(todo_items_fts, 10.0, 2.0, 4.0) ASC,
                        CASE WHEN t.status IN (0, 1) THEN 0 ELSE 1 END ASC,
                        t.priority DESC,
                        t.updated_at DESC
                    LIMIT @limit
                    """;
            }
            else if (searchMode == SearchExecutionMode.BigramFts)
            {
                // Rank CJK 2-char & mixed short-token hits via indexed bigram FTS5 + native BM25 (no full-table LIKE scan).
                cmd.CommandText = $"""
                    SELECT {SelectAliasedItemColumns}
                    FROM todo_items t
                    INNER JOIN todo_items_fts_bigrams ON todo_items_fts_bigrams.task_id = t.id
                    {whereSql}
                    ORDER BY
                        bm25(todo_items_fts_bigrams, 0.0, 10.0, 2.0, 4.0) ASC,
                        CASE WHEN t.status IN (0, 1) THEN 0 ELSE 1 END ASC,
                        t.priority DESC,
                        t.updated_at DESC
                    LIMIT @limit
                    """;
            }
            else
            {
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
            }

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
        CancellationToken cancellationToken = default,
        bool includeUnassigned = false)
    {
        var todayIso = FormatDateOnly(today);

        return await _context.ExecuteAsync(async connection =>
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

    public async Task AddAsync(TodoItem item, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);

        await _context.ExecuteAsync(async connection =>
        {
            await using var transaction = SqliteConnectionContext.BeginImmediateTransaction(connection);

            try
            {
                await InsertItemAsync(connection, transaction, item, cancellationToken).ConfigureAwait(false);
                await ReplaceSubTasksAsync(connection, transaction, item, cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdateAsync(TodoItem item, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);

        await _context.ExecuteAsync(async connection =>
        {
            await using var transaction = SqliteConnectionContext.BeginImmediateTransaction(connection);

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
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task UpsertSnapshotAsync(TodoItem item, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);

        await _context.ExecuteAsync(async connection =>
        {
            await using var transaction = SqliteConnectionContext.BeginImmediateTransaction(connection);

            try
            {
                await UpsertItemInternalAsync(connection, transaction, item, cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<TodoItem?> DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        return await _context.ExecuteAsync(async connection =>
        {
            await using var transaction = SqliteConnectionContext.BeginImmediateTransaction(connection);

            try
            {
                var existing = await GetByIdInternalAsync(connection, transaction, id, cancellationToken)
                    .ConfigureAwait(false);

                if (existing is null)
                {
                    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                    return null;
                }

                await DeleteItemByIdInternalAsync(connection, transaction, id, cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return existing;
            }
            catch
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<Dictionary<Guid, (string ContentHash, float[] Vector)>> LoadTaskEmbeddingsAsync(
        string modelName,
        CancellationToken cancellationToken = default)
    {
        return await _context.ExecuteAsync(async connection =>
        {
            var map = new Dictionary<Guid, (string ContentHash, float[] Vector)>();
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                SELECT task_id, content_hash, vector_blob
                FROM todo_embeddings
                WHERE model = @model
                """;
            cmd.Parameters.AddWithValue("@model", modelName);

            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var taskId = Guid.Parse(reader.GetString(0));
                var hash = reader.GetString(1);
                var blob = (byte[])reader.GetValue(2);
                map[taskId] = (hash, Search.SqliteHybridSearchService.DeserializeFloatArray(blob));
            }

            return map;
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task UpsertTaskEmbeddingsAsync(
        string modelName,
        IReadOnlyList<(Guid TaskId, string ContentHash, float[] Vector)> entries,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        if (entries.Count == 0)
        {
            return;
        }

        await _context.ExecuteAsync(async connection =>
        {
            await using var transaction = SqliteConnectionContext.BeginImmediateTransaction(connection);
            try
            {
                var updatedIso = now.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
                foreach (var (taskId, contentHash, vector) in entries)
                {
                    await using var cmd = connection.CreateCommand();
                    cmd.Transaction = transaction;
                    cmd.CommandText = """
                        INSERT INTO todo_embeddings (task_id, model, content_hash, dimensions, vector_blob, updated_at)
                        SELECT @task_id, @model, @content_hash, @dimensions, @vector_blob, @updated_at
                        WHERE EXISTS (SELECT 1 FROM todo_items WHERE id = @task_id)
                        ON CONFLICT(task_id, model) DO UPDATE SET
                            content_hash = excluded.content_hash,
                            dimensions = excluded.dimensions,
                            vector_blob = excluded.vector_blob,
                            updated_at = excluded.updated_at
                        """;
                    cmd.Parameters.AddWithValue("@task_id", taskId.ToString("D"));
                    cmd.Parameters.AddWithValue("@model", modelName);
                    cmd.Parameters.AddWithValue("@content_hash", contentHash);
                    cmd.Parameters.AddWithValue("@dimensions", vector.Length);
                    cmd.Parameters.AddWithValue("@vector_blob", Search.SqliteHybridSearchService.SerializeFloatArray(vector));
                    cmd.Parameters.AddWithValue("@updated_at", updatedIso);
                    await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task UpsertItemInternalAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        TodoItem item,
        CancellationToken cancellationToken)
    {
        var updated = await UpdateItemAsync(connection, transaction, item, cancellationToken).ConfigureAwait(false);
        if (updated == 0)
        {
            await InsertItemAsync(connection, transaction, item, cancellationToken).ConfigureAwait(false);
        }

        await ReplaceSubTasksAsync(connection, transaction, item, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task DeleteItemByIdInternalAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Guid id,
        CancellationToken cancellationToken)
    {
        var idStr = id.ToString("D");
        await DeleteBigramsInternalAsync(connection, transaction, idStr, cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "DELETE FROM todo_items WHERE id = @id";
        cmd.Parameters.AddWithValue("@id", idStr);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<TodoItem?> GetByIdInternalAsync(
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

    internal static string NormalizeTitleKey(string title) => title.Trim().ToUpperInvariant();

    public Task<bool> HasActiveTitleAsync(string title, CancellationToken cancellationToken) =>
        _context.ExecuteAsync(connection => HasActiveTitleAsync(connection, null, title, cancellationToken), cancellationToken);

    internal static async Task<bool> HasActiveTitleAsync(
        SqliteConnection connection, SqliteTransaction? transaction, string title, CancellationToken cancellationToken)
    {
        var titleKey = NormalizeTitleKey(title);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("@titleKey", titleKey);
        command.CommandText = "SELECT EXISTS (SELECT 1 FROM todo_items WHERE status IN (0, 1) AND title_key = @titleKey)";
        if ((long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))! != 0)
        {
            return true;
        }

        // Older clients can still write this database. Their writes leave the index key unset.
        command.CommandText = "SELECT title FROM todo_items WHERE status IN (0, 1) AND title_key IS NULL";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (NormalizeTitleKey(reader.GetString(0)) == titleKey)
            {
                return true;
            }
        }

        return false;
    }

    internal static async Task InsertItemAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        TodoItem item,
        CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            INSERT INTO todo_items (
                id, title, title_key, notes, status, priority, due_date, tags_json, tags_text,
                created_at, updated_at, completed_at,
                assignee_id, assignee_name, assigned_by_id, assigned_by_name
            ) VALUES (
                @id, @title, @title_key, @notes, @status, @priority, @due_date, @tags_json, @tags_text,
                @created_at, @updated_at, @completed_at,
                @assignee_id, @assignee_name, @assigned_by_id, @assigned_by_name
            )
            """;

        BindItemParameters(cmd, item);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await SyncNormalizedTagsAndBigramsAsync(
            connection,
            transaction,
            item.Id.ToString("D"),
            item.Title,
            item.Notes,
            item.Tags,
            cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<int> UpdateItemAsync(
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
                title_key = @title_key,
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
        var affected = await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        if (affected > 0)
        {
            await SyncNormalizedTagsAndBigramsAsync(
                connection,
                transaction,
                item.Id.ToString("D"),
                item.Title,
                item.Notes,
                item.Tags,
                cancellationToken).ConfigureAwait(false);
        }

        return affected;
    }

    internal static async Task SyncNormalizedTagsAndBigramsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string taskId,
        string title,
        string notes,
        IReadOnlyList<string> tags,
        CancellationToken cancellationToken)
    {
        await using (var delTags = connection.CreateCommand())
        {
            delTags.Transaction = transaction;
            delTags.CommandText = "DELETE FROM todo_tags WHERE task_id = @task_id";
            delTags.Parameters.AddWithValue("@task_id", taskId);
            await delTags.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        var seenTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawTag in tags)
        {
            var normalized = rawTag?.Trim().ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(normalized) || !seenTags.Add(normalized))
            {
                continue;
            }

            await using var insTag = connection.CreateCommand();
            insTag.Transaction = transaction;
            insTag.CommandText = "INSERT OR IGNORE INTO todo_tags (task_id, tag_lower) VALUES (@task_id, @tag)";
            insTag.Parameters.AddWithValue("@task_id", taskId);
            insTag.Parameters.AddWithValue("@tag", normalized);
            await insTag.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await DeleteBigramsInternalAsync(connection, transaction, taskId, cancellationToken).ConfigureAwait(false);

        await using var insFts = connection.CreateCommand();
        insFts.Transaction = transaction;
        insFts.CommandText = """
            INSERT INTO todo_items_fts_bigrams (task_id, title_tokens, notes_tokens, tags_tokens)
            VALUES (@task_id, @title_tokens, @notes_tokens, @tags_tokens)
            """;
        insFts.Parameters.AddWithValue("@task_id", taskId);
        insFts.Parameters.AddWithValue("@title_tokens", TokenizeForBigramFts(title));
        insFts.Parameters.AddWithValue("@notes_tokens", TokenizeForBigramFts(notes));
        insFts.Parameters.AddWithValue("@tags_tokens", TokenizeForBigramFts(string.Join(' ', tags)));
        await insFts.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task DeleteBigramsInternalAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string taskId,
        CancellationToken cancellationToken)
    {
        await using var delFts = connection.CreateCommand();
        delFts.Transaction = transaction;
        delFts.CommandText = "DELETE FROM todo_items_fts_bigrams WHERE task_id = @task_id";
        delFts.Parameters.AddWithValue("@task_id", taskId);
        await delFts.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static string TokenizeForBigramFts(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var tokens = new List<string>();
        var currentLatin = new StringBuilder();
        var currentCjk = new List<char>();

        void FlushLatin()
        {
            if (currentLatin.Length > 0)
            {
                tokens.Add(currentLatin.ToString());
                currentLatin.Clear();
            }
        }

        void FlushCjk()
        {
            if (currentCjk.Count == 0)
            {
                return;
            }

            if (currentCjk.Count == 1)
            {
                tokens.Add(currentCjk[0].ToString());
            }
            else
            {
                for (var i = 0; i < currentCjk.Count - 1; i++)
                {
                    tokens.Add(new string([currentCjk[i], currentCjk[i + 1]]));
                }
            }

            currentCjk.Clear();
        }

        foreach (var ch in text.ToLowerInvariant())
        {
            if (IsCjkChar(ch))
            {
                FlushLatin();
                currentCjk.Add(ch);
            }
            else if (char.IsLetterOrDigit(ch))
            {
                FlushCjk();
                currentLatin.Append(ch);
            }
            else
            {
                FlushLatin();
                FlushCjk();
            }
        }

        FlushLatin();
        FlushCjk();
        return string.Join(' ', tokens);
    }

    private static bool IsCjkChar(char ch) =>
        (ch >= '\u4E00' && ch <= '\u9FFF')
        || (ch >= '\u3400' && ch <= '\u4DBF')
        || (ch >= '\u3040' && ch <= '\u30FF')
        || (ch >= '\uAC00' && ch <= '\uD7AF');

    internal static async Task ReplaceSubTasksAsync(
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

    internal static string FormatDateOnly(DateOnly date) => date.ToString(IsoDateFormat, CultureInfo.InvariantCulture);

    private static void BindItemParameters(SqliteCommand cmd, TodoItem item)
    {
        var tagsJson = JsonSerializer.Serialize(item.Tags, JsonOptions);
        var tagsText = string.Join(' ', item.Tags);

        cmd.Parameters.AddWithValue("@id", item.Id.ToString("D"));
        cmd.Parameters.AddWithValue("@title", item.Title);
        cmd.Parameters.AddWithValue("@title_key", NormalizeTitleKey(item.Title));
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

    private enum SearchJoinMode
    {
        Subquery = 0,
        DirectJoin = 1,
    }

    private enum SearchExecutionMode
    {
        NoneOrLike = 0,
        TrigramFts = 1,
        BigramFts = 2,
    }

    private static SearchExecutionMode AppendSearchClause(
        SqliteCommand cmd,
        List<string> whereClauses,
        string? searchText,
        SearchJoinMode joinMode = SearchJoinMode.Subquery)
    {
        if (string.IsNullOrWhiteSpace(searchText))
        {
            return SearchExecutionMode.NoneOrLike;
        }

        var tokens = searchText
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (tokens.Length == 0)
        {
            return SearchExecutionMode.NoneOrLike;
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

            whereClauses.Add(joinMode == SearchJoinMode.DirectJoin
                ? "todo_items_fts MATCH @ftsQuery"
                : "t.rowid IN (SELECT rowid FROM todo_items_fts WHERE todo_items_fts MATCH @ftsQuery)");
            cmd.Parameters.AddWithValue("@ftsQuery", ftsBuilder.ToString());
            return SearchExecutionMode.TrigramFts;
        }

        // For 2-char Chinese words (e.g. "组会", "周报") and mixed short tokens (e.g. "AI 测试"),
        // use the indexed bigram FTS5 table + BM25 instead of degenerating into a full-table LIKE scan.
        var bigramTokens = TokenizeForBigramFts(searchText)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (bigramTokens.Length > 0)
        {
            var bigramBuilder = new StringBuilder();
            for (var i = 0; i < bigramTokens.Length; i++)
            {
                if (i > 0)
                {
                    bigramBuilder.Append(' ');
                }

                bigramBuilder.Append('"');
                bigramBuilder.Append(bigramTokens[i].Replace("\"", "\"\"", StringComparison.Ordinal));
                bigramBuilder.Append('"');
            }

            whereClauses.Add(joinMode == SearchJoinMode.DirectJoin
                ? "todo_items_fts_bigrams MATCH @ftsBigramQuery"
                : "t.id IN (SELECT task_id FROM todo_items_fts_bigrams WHERE todo_items_fts_bigrams MATCH @ftsBigramQuery)");
            cmd.Parameters.AddWithValue("@ftsBigramQuery", bigramBuilder.ToString());
            return SearchExecutionMode.BigramFts;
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

        return SearchExecutionMode.NoneOrLike;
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
