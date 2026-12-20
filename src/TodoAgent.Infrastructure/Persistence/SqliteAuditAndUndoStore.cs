using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TodoAgent.Domain.Abstractions;
using TodoAgent.Domain.Models;
using TodoAgent.Domain.Undo;

namespace TodoAgent.Infrastructure.Persistence;

/// <summary>
/// Persists pending/completed AI agent runs (<c>agent_runs</c>) and incremental Undo/Redo stacks (<c>undo_history</c>).
/// </summary>
internal sealed class SqliteAuditAndUndoStore(SqliteConnectionContext context)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task SavePendingAgentRunAsync(
        Guid runId,
        string planJson,
        string traceJson,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        await context.WriteAsync(async (connection, transaction) =>
        {
            var updatedIso = now.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

            await using (var supersedeCmd = connection.CreateCommand())
            {
                supersedeCmd.Transaction = transaction;
                supersedeCmd.CommandText = """
                    UPDATE agent_runs
                    SET status = 'superseded', updated_at = @updated_at
                    WHERE status = 'pending' AND run_id <> @run_id
                    """;
                supersedeCmd.Parameters.AddWithValue("@updated_at", updatedIso);
                supersedeCmd.Parameters.AddWithValue("@run_id", runId.ToString("D"));
                await supersedeCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using var insCmd = connection.CreateCommand();
            insCmd.Transaction = transaction;
            insCmd.CommandText = """
                INSERT INTO agent_runs (run_id, status, plan_json, trace_json, updated_at)
                VALUES (@run_id, 'pending', @plan_json, @trace_json, @updated_at)
                ON CONFLICT(run_id) DO UPDATE SET
                    status = 'pending',
                    plan_json = excluded.plan_json,
                    trace_json = excluded.trace_json,
                    updated_at = excluded.updated_at
                WHERE agent_runs.status = 'pending'
                """;
            insCmd.Parameters.AddWithValue("@run_id", runId.ToString("D"));
            insCmd.Parameters.AddWithValue("@plan_json", planJson);
            insCmd.Parameters.AddWithValue("@trace_json", traceJson);
            insCmd.Parameters.AddWithValue("@updated_at", updatedIso);
            await insCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public Task<(Guid RunId, string PlanJson, string TraceJson)?> LoadLatestPendingAgentRunAsync(
        CancellationToken cancellationToken = default) =>
        context.ExecuteAsync(async connection =>
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                SELECT run_id, plan_json, trace_json
                FROM agent_runs
                WHERE status = 'pending'
                ORDER BY updated_at DESC
                LIMIT 1
                """;
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
                ? (Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.GetString(2))
                : ((Guid, string, string)?)null;
        }, cancellationToken);

    public Task ClearPendingAgentRunsAsync(CancellationToken cancellationToken = default) =>
        MarkPendingAgentRunsAsync("dismissed", DateTimeOffset.UtcNow, cancellationToken);

    public Task MarkPendingAgentRunsAsync(
        string finalStatus,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var normalizedStatus = string.IsNullOrWhiteSpace(finalStatus) ? "dismissed" : finalStatus.Trim().ToLowerInvariant();
        return context.WriteAsync(async (connection, transaction) =>
        {
            await using var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = "UPDATE agent_runs SET status = @status, updated_at = @updated_at WHERE status = 'pending'";
            cmd.Parameters.AddWithValue("@status", normalizedStatus);
            cmd.Parameters.AddWithValue("@updated_at", now.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken);
    }

    public Task<IReadOnlyList<PersistedAgentRun>> ListRecentRunsAsync(
        int limit = 20,
        CancellationToken cancellationToken = default)
    {
        var bounded = Math.Clamp(limit, 1, 200);
        return context.ExecuteAsync<IReadOnlyList<PersistedAgentRun>>(async connection =>
        {
            var results = new List<PersistedAgentRun>();
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                SELECT run_id, status, plan_json, trace_json, updated_at
                FROM agent_runs
                ORDER BY updated_at DESC
                LIMIT @limit
                """;
            cmd.Parameters.AddWithValue("@limit", bounded);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                results.Add(new PersistedAgentRun(
                    RunId: Guid.Parse(reader.GetString(0)),
                    Status: reader.GetString(1),
                    PlanJson: reader.GetString(2),
                    TraceJson: reader.GetString(3),
                    UpdatedAt: DateTimeOffset.Parse(reader.GetString(4), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)));
            }

            return results;
        }, cancellationToken);
    }

    public Task<(IReadOnlyList<UndoBatch> UndoStack, IReadOnlyList<UndoBatch> RedoStack)> LoadUndoHistoryAsync(
        CancellationToken cancellationToken = default) =>
        context.ExecuteAsync(async connection =>
        {
            var undoList = new List<UndoBatch>();
            var redoList = new List<UndoBatch>();

            await using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT stack_kind, batch_json FROM undo_history ORDER BY stack_kind ASC, sort_order ASC";

            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var dto = JsonSerializer.Deserialize<PersistedUndoBatchDto>(reader.GetString(1), JsonOptions);
                if (dto is null)
                {
                    continue;
                }

                var batch = UndoBatch.Create(
                    dto.Description,
                    dto.CreatedAt,
                    previousStates: dto.PreviousStates.Select(ToTodoItem),
                    createdTaskIds: dto.CreatedTaskIds,
                    expectedCurrentUpdatedAt: dto.ExpectedCurrentUpdatedAt,
                    batchId: dto.BatchId);

                if (string.Equals(reader.GetString(0), "redo", StringComparison.OrdinalIgnoreCase))
                {
                    redoList.Add(batch);
                }
                else
                {
                    undoList.Add(batch);
                }
            }

            return ((IReadOnlyList<UndoBatch>)undoList, (IReadOnlyList<UndoBatch>)redoList);
        }, cancellationToken);

    public Task SaveUndoHistoryAsync(
        IReadOnlyList<UndoBatch> undoStack,
        IReadOnlyList<UndoBatch> redoStack,
        CancellationToken cancellationToken = default) =>
        context.WriteAsync(async (connection, transaction) =>
        {
            var existingIds = new HashSet<string>(StringComparer.Ordinal);
            await using (var selCmd = connection.CreateCommand())
            {
                selCmd.Transaction = transaction;
                selCmd.CommandText = "SELECT entry_id FROM undo_history";
                await using var reader = await selCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    existingIds.Add(reader.GetString(0));
                }
            }

            var desiredIds = new HashSet<string>(StringComparer.Ordinal);
            await SyncStackIncrementalAsync(connection, transaction, "undo", undoStack, existingIds, desiredIds, cancellationToken).ConfigureAwait(false);
            await SyncStackIncrementalAsync(connection, transaction, "redo", redoStack, existingIds, desiredIds, cancellationToken).ConfigureAwait(false);

            foreach (var staleId in existingIds)
            {
                if (desiredIds.Contains(staleId))
                {
                    continue;
                }

                await using var delCmd = connection.CreateCommand();
                delCmd.Transaction = transaction;
                delCmd.CommandText = "DELETE FROM undo_history WHERE entry_id = @id";
                delCmd.Parameters.AddWithValue("@id", staleId);
                await delCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }, cancellationToken);

    private static async Task SyncStackIncrementalAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string stackKind,
        IReadOnlyList<UndoBatch> batches,
        HashSet<string> existingIds,
        HashSet<string> desiredIds,
        CancellationToken cancellationToken)
    {
        for (var i = 0; i < batches.Count; i++)
        {
            var batch = batches[i];
            var entryId = $"{stackKind}:{batch.BatchId:D}:{i}";
            desiredIds.Add(entryId);
            if (existingIds.Contains(entryId))
            {
                continue;
            }

            var dto = new PersistedUndoBatchDto(
                batch.BatchId,
                batch.Description,
                batch.CreatedAt,
                batch.PreviousStates.Select(FromTodoItem).ToList(),
                [.. batch.CreatedTaskIds],
                batch.ExpectedCurrentUpdatedAt.ToDictionary(kv => kv.Key, kv => kv.Value));

            await using var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = """
                INSERT INTO undo_history (entry_id, stack_kind, sort_order, batch_json, created_at)
                VALUES (@entry_id, @stack_kind, @sort_order, @batch_json, @created_at)
                """;
            cmd.Parameters.AddWithValue("@entry_id", entryId);
            cmd.Parameters.AddWithValue("@stack_kind", stackKind);
            cmd.Parameters.AddWithValue("@sort_order", i);
            cmd.Parameters.AddWithValue("@batch_json", JsonSerializer.Serialize(dto, JsonOptions));
            cmd.Parameters.AddWithValue("@created_at", batch.CreatedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static PersistedTodoItemDto FromTodoItem(TodoItem item) => new(
        item.Id, item.Title, item.Notes, item.Status, item.Priority, item.DueDate,
        [.. item.Tags],
        item.SubTasks.Select(s => new PersistedSubTaskDto(s.Id, s.Title, s.IsCompleted, s.SortOrder)).ToList(),
        item.CreatedAt, item.UpdatedAt, item.CompletedAt,
        item.AssigneeId, item.AssigneeName, item.AssignedById, item.AssignedByName,
        item.SequentialChecklist, item.InboxConfirmed);

    private static TodoItem ToTodoItem(PersistedTodoItemDto dto) => TodoItem.Rehydrate(
        dto.Id, dto.Title, dto.Notes, dto.Status, dto.Priority, dto.DueDate, dto.Tags,
        dto.SubTasks.Select(s => SubTaskItem.Rehydrate(s.Id, s.Title, s.IsCompleted, s.SortOrder)),
        dto.CreatedAt, dto.UpdatedAt, dto.CompletedAt,
        dto.AssigneeId, dto.AssigneeName, dto.AssignedById, dto.AssignedByName,
        dto.SequentialChecklist, dto.InboxConfirmed);

    private sealed record PersistedSubTaskDto(Guid Id, string Title, bool IsCompleted, int SortOrder);

    private sealed record PersistedTodoItemDto(
        Guid Id, string Title, string Notes, TodoStatus Status, TodoPriority Priority, DateOnly? DueDate,
        List<string> Tags, List<PersistedSubTaskDto> SubTasks,
        DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, DateTimeOffset? CompletedAt,
        Guid? AssigneeId, string? AssigneeName, Guid? AssignedById, string? AssignedByName,
        bool SequentialChecklist = false, bool InboxConfirmed = false);

    private sealed record PersistedUndoBatchDto(
        Guid BatchId, string Description, DateTimeOffset CreatedAt,
        List<PersistedTodoItemDto> PreviousStates, List<Guid> CreatedTaskIds,
        Dictionary<Guid, DateTimeOffset> ExpectedCurrentUpdatedAt);
}
