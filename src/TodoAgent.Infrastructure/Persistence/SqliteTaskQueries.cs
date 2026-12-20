using System.Diagnostics;
using Microsoft.Data.Sqlite;
using Serilog;
using TodoAgent.Domain.Models;
using TodoAgent.Domain.Validation;
using static TodoAgent.Infrastructure.Persistence.SqliteTaskRows;

namespace TodoAgent.Infrastructure.Persistence;

internal sealed class SqliteTaskQueries(SqliteConnectionContext context, ILogger? logger)
{
    private const string SelectAliasedItemColumns = """
        t.id, t.title, t.notes, t.status, t.priority, t.due_date, t.tags_json,
        t.created_at, t.updated_at, t.completed_at,
        t.assignee_id, t.assignee_name, t.assigned_by_id, t.assigned_by_name, t.sequential_checklist, t.inbox_confirmed
        """;

    public Task<TodoItem?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        context.ExecuteAsync(
            connection => GetByIdInternalAsync(connection, transaction: null, id, cancellationToken),
            cancellationToken);

    public Task<IReadOnlyList<TodoItem>> GetByIdsAsync(IEnumerable<Guid> ids, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var distinctIds = ids.Where(id => id != Guid.Empty).Distinct().ToList();
        if (distinctIds.Count == 0)
        {
            return Task.FromResult<IReadOnlyList<TodoItem>>([]);
        }

        return context.ExecuteAsync(async connection =>
        {
            await using var cmd = connection.CreateCommand();
            var placeholders = new List<string>(distinctIds.Count);
            for (var i = 0; i < distinctIds.Count; i++)
            {
                var paramName = $"@id{i}";
                placeholders.Add(paramName);
                cmd.Parameters.AddWithValue(paramName, distinctIds[i].ToString("D"));
            }

            cmd.CommandText = $"SELECT {SelectItemColumns} FROM todo_items WHERE id IN ({string.Join(", ", placeholders)})";
            return await ReadItemsAsync(cmd, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);
    }

    public Task<IReadOnlyList<TodoItem>> ListAllTasksAsync(CancellationToken cancellationToken = default) =>
        context.ExecuteAsync(async connection =>
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = $"SELECT {SelectAliasedItemColumns} FROM todo_items t ORDER BY t.updated_at DESC";
            return await ReadItemsAsync(cmd, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

    public async Task<IReadOnlyList<TodoItem>> QueryAsync(
        TodoQuery query, DateOnly today, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var sw = Stopwatch.StartNew();

        var items = await context.ExecuteAsync(async connection =>
        {
            await using var cmd = connection.CreateCommand();
            var whereClauses = new List<string>();
            var todayIso = FormatDateOnly(today);

            switch (query.View)
            {
                case TodoViewFilter.Inbox:
                    whereClauses.Add("t.status IN (0, 1) AND t.inbox_confirmed = 0");
                    break;
                case TodoViewFilter.Today:
                    whereClauses.Add("t.status IN (0, 1) AND t.due_date = @today");
                    cmd.Parameters.AddWithValue("@today", todayIso);
                    break;
                case TodoViewFilter.Future:
                    whereClauses.Add("t.status IN (0, 1) AND t.due_date > @today");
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

            _ = AppendSearchClause(cmd, whereClauses, query.SearchText, directJoin: false);

            var whereSql = whereClauses.Count == 0 ? string.Empty : $"WHERE {string.Join(" AND ", whereClauses)}";
            var dateOrder = query.View == TodoViewFilter.Future ? "t.due_date ASC," : string.Empty;
            cmd.CommandText = $"""
                SELECT {SelectAliasedItemColumns}
                FROM todo_items t
                {whereSql}
                ORDER BY
                    {dateOrder}
                    CASE WHEN t.status IN (0, 1) THEN 0 ELSE 1 END ASC,
                    t.priority DESC,
                    CASE WHEN t.due_date IS NULL THEN 1 ELSE 0 END ASC,
                    t.due_date ASC,
                    t.updated_at DESC
                LIMIT @limit
                """;
            cmd.Parameters.AddWithValue("@limit", query.Limit);

            return await ReadItemsAsync(cmd, cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);

        sw.Stop();
        logger?.Debug(
            "SQLite QueryAsync View={View} Search={Search} Assignee={Assignee} Returned={Count} ElapsedMs={ElapsedMs}",
            query.View, query.SearchText ?? string.Empty, query.AssigneeId?.ToString("D") ?? "*", items.Count, sw.ElapsedMilliseconds);
        return items;
    }

    public Task<IReadOnlyList<TodoItem>> ListTasksByAssigneeAsync(Guid assigneeId, CancellationToken cancellationToken = default) =>
        assigneeId == Guid.Empty
            ? Task.FromResult<IReadOnlyList<TodoItem>>([])
            : context.ExecuteAsync(async connection =>
            {
                await using var cmd = connection.CreateCommand();
                cmd.CommandText = $"""
                    SELECT {SelectAliasedItemColumns}
                    FROM todo_items t
                    WHERE t.assignee_id = @assigneeId
                    ORDER BY t.updated_at DESC
                    """;
                cmd.Parameters.AddWithValue("@assigneeId", assigneeId.ToString("D"));
                return await ReadItemsAsync(cmd, cancellationToken).ConfigureAwait(false);
            }, cancellationToken);

    public Task<IReadOnlyList<TodoItem>> SearchAsync(
        string searchText, int limit = 50, bool includeArchived = false, CancellationToken cancellationToken = default)
    {
        var validatedLimit = DomainRules.ValidateQueryLimit(limit);
        var normalized = string.IsNullOrWhiteSpace(searchText) ? null : searchText.Trim();

        return context.ExecuteAsync(async connection =>
        {
            await using var cmd = connection.CreateCommand();
            var whereClauses = new List<string>();
            if (!includeArchived)
            {
                whereClauses.Add("t.status != 3");
            }

            var searchMode = AppendSearchClause(cmd, whereClauses, normalized, directJoin: true);
            var (joinSql, bm25Order) = searchMode switch
            {
                SearchExecutionMode.TrigramFts => (
                    "INNER JOIN todo_items_fts ON todo_items_fts.rowid = t.rowid",
                    "bm25(todo_items_fts, 10.0, 2.0, 4.0) ASC,"),
                SearchExecutionMode.BigramFts => (
                    "INNER JOIN todo_items_fts_bigrams ON todo_items_fts_bigrams.task_id = t.id",
                    "bm25(todo_items_fts_bigrams, 0.0, 10.0, 2.0, 4.0) ASC,"),
                _ => (string.Empty, string.Empty),
            };

            var whereSql = whereClauses.Count == 0 ? string.Empty : $"WHERE {string.Join(" AND ", whereClauses)}";
            cmd.CommandText = $"""
                SELECT {SelectAliasedItemColumns}
                FROM todo_items t
                {joinSql}
                {whereSql}
                ORDER BY
                    {bm25Order}
                    CASE WHEN t.status IN (0, 1) THEN 0 ELSE 1 END ASC,
                    t.priority DESC,
                    t.updated_at DESC
                LIMIT @limit
                """;
            cmd.Parameters.AddWithValue("@limit", validatedLimit);

            return await ReadItemsAsync(cmd, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);
    }

    public Task<IReadOnlyList<TodoItem>> ListOverdueAsync(DateOnly today, int limit = 50, CancellationToken cancellationToken = default) =>
        QueryAsync(new TodoQuery(view: TodoViewFilter.Overdue, limit: limit), today, cancellationToken);

    public Task<WorkloadSummary> GetWorkloadSummaryAsync(
        DateOnly today, Guid? assigneeId = null, CancellationToken cancellationToken = default, bool includeUnassigned = false) =>
        context.ExecuteAsync(async connection =>
        {
            await using var cmd = connection.CreateCommand();
            var whereSql = assigneeId is { } aid && aid != Guid.Empty
                ? includeUnassigned ? "WHERE assignee_id = @assigneeId OR assignee_id IS NULL" : "WHERE assignee_id = @assigneeId"
                : string.Empty;

            cmd.CommandText = $"""
                SELECT
                    SUM(CASE WHEN status = 0 THEN 1 ELSE 0 END),
                    SUM(CASE WHEN status = 1 THEN 1 ELSE 0 END),
                    SUM(CASE WHEN status IN (0, 1) AND due_date = @today THEN 1 ELSE 0 END),
                    SUM(CASE WHEN status IN (0, 1) AND due_date IS NOT NULL AND due_date < @today THEN 1 ELSE 0 END),
                    SUM(CASE WHEN status = 2 THEN 1 ELSE 0 END),
                    SUM(CASE WHEN status = 3 THEN 1 ELSE 0 END),
                    SUM(CASE WHEN status IN (0, 1) AND priority = 0 THEN 1 ELSE 0 END),
                    SUM(CASE WHEN status IN (0, 1) AND priority = 1 THEN 1 ELSE 0 END),
                    SUM(CASE WHEN status IN (0, 1) AND priority = 2 THEN 1 ELSE 0 END),
                    SUM(CASE WHEN status IN (0, 1) AND priority = 3 THEN 1 ELSE 0 END),
                    SUM(CASE WHEN status IN (0, 1) AND due_date > @today THEN 1 ELSE 0 END),
                    SUM(CASE WHEN status IN (0, 1) AND inbox_confirmed = 1 THEN 1 ELSE 0 END)
                FROM todo_items
                {whereSql}
                """;
            cmd.Parameters.AddWithValue("@today", FormatDateOnly(today));
            if (assigneeId is { } validAid && validAid != Guid.Empty)
            {
                cmd.Parameters.AddWithValue("@assigneeId", validAid.ToString("D"));
            }

            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return EmptySummary(today);
            }

            static int ReadInt(SqliteDataReader r, int i) => r.IsDBNull(i) ? 0 : r.GetInt32(i);
            var (pending, inProgress, dueToday, overdue, completed, archived) =
                (ReadInt(reader, 0), ReadInt(reader, 1), ReadInt(reader, 2), ReadInt(reader, 3), ReadInt(reader, 4), ReadInt(reader, 5));
            var (low, medium, high, urgent) = (ReadInt(reader, 6), ReadInt(reader, 7), ReadInt(reader, 8), ReadInt(reader, 9));

            return new WorkloadSummary(
                AsOfDate: today,
                TotalActiveCount: pending + inProgress,
                PendingCount: pending,
                InProgressCount: inProgress,
                DueTodayCount: dueToday,
                FutureCount: ReadInt(reader, 10),
                ConfirmedActiveCount: ReadInt(reader, 11),
                OverdueCount: overdue,
                CompletedCount: completed,
                ArchivedCount: archived,
                HighOrUrgentActiveCount: high + urgent,
                ActiveByPriority: new Dictionary<TodoPriority, int>
                {
                    [TodoPriority.Low] = low,
                    [TodoPriority.Medium] = medium,
                    [TodoPriority.High] = high,
                    [TodoPriority.Urgent] = urgent,
                });
        }, cancellationToken);

    public Task<bool> HasActiveTitleAsync(string title, CancellationToken cancellationToken) =>
        context.ExecuteAsync(connection => HasActiveTitleAsync(connection, null, title, cancellationToken), cancellationToken);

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

        // Check rows whose title_key was invalidated by external writes.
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

    private enum SearchExecutionMode { NoneOrLike, TrigramFts, BigramFts }

    private static SearchExecutionMode AppendSearchClause(
        SqliteCommand cmd, List<string> whereClauses, string? searchText, bool directJoin)
    {
        if (string.IsNullOrWhiteSpace(searchText))
        {
            return SearchExecutionMode.NoneOrLike;
        }

        var tokens = searchText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0)
        {
            return SearchExecutionMode.NoneOrLike;
        }

        if (tokens.All(token => token.Length >= 3))
        {
            whereClauses.Add(directJoin
                ? "todo_items_fts MATCH @ftsQuery"
                : "t.rowid IN (SELECT rowid FROM todo_items_fts WHERE todo_items_fts MATCH @ftsQuery)");
            cmd.Parameters.AddWithValue("@ftsQuery", BuildFtsMatchQuery(tokens));
            return SearchExecutionMode.TrigramFts;
        }

        var bigramTokens = SqliteTaskIndex.TokenizeForBigramFts(searchText)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (bigramTokens.Length > 0)
        {
            whereClauses.Add(directJoin
                ? "todo_items_fts_bigrams MATCH @ftsBigramQuery"
                : "t.id IN (SELECT task_id FROM todo_items_fts_bigrams WHERE todo_items_fts_bigrams MATCH @ftsBigramQuery)");
            cmd.Parameters.AddWithValue("@ftsBigramQuery", BuildFtsMatchQuery(bigramTokens));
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

    private static string BuildFtsMatchQuery(string[] tokens) =>
        string.Join(' ', tokens.Select(t => $"\"{t.Replace("\"", "\"\"", StringComparison.Ordinal)}\""));

    private static string EscapeLikePattern(string value) => value
        .Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("%", "\\%", StringComparison.Ordinal)
        .Replace("_", "\\_", StringComparison.Ordinal);

    private static WorkloadSummary EmptySummary(DateOnly today) => new(
        today, 0, 0, 0, 0, 0, 0, 0, 0,
        new Dictionary<TodoPriority, int>
        {
            [TodoPriority.Low] = 0,
            [TodoPriority.Medium] = 0,
            [TodoPriority.High] = 0,
            [TodoPriority.Urgent] = 0,
        });
}
