using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Serilog;
using TodoAgent.Domain.Agent;
using TodoAgent.Domain.Models;
using TodoAgent.Domain.Team;
using TodoAgent.Domain.Undo;
using TodoAgent.Domain.Validation;
using TodoAgent.Infrastructure.Sync;

namespace TodoAgent.Infrastructure.Persistence;

/// <summary>
/// Executes atomic BEGIN IMMEDIATE multi-entity SQLite transactions: AI action plan application,
/// optimistic-concurrency-protected Undo/Redo restoration, undo history persistence, and LAN sync snapshots.
/// </summary>
internal sealed class SqlitePlanTransactionStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly SqliteConnectionContext _context;
    private readonly ILogger? _logger;

    public SqlitePlanTransactionStore(SqliteConnectionContext context, ILogger? logger = null)
    {
        _context = context;
        _logger = logger;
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

        var result = await _context.ExecuteAsync(async connection =>
        {
            await using var transaction = SqliteConnectionContext.BeginImmediateTransaction(connection);

            try
            {
                await MarkPlanAppliedInTransactionAsync(connection, transaction, plan.PlanId, now, cancellationToken)
                    .ConfigureAwait(false);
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

                        if (await SqliteTodoTaskStore.HasActiveTitleAsync(connection, transaction, created.Title, cancellationToken).ConfigureAwait(false))
                        {
                            throw new DomainException("DUPLICATE_TASK_TITLE", $"Active task '{created.Title}' already exists.");
                        }

                        await SqliteTodoTaskStore.InsertItemAsync(connection, transaction, created, cancellationToken).ConfigureAwait(false);
                        await SqliteTodoTaskStore.ReplaceSubTasksAsync(connection, transaction, created, cancellationToken).ConfigureAwait(false);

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
                        var dbItem = await SqliteTodoTaskStore
                            .GetByIdInternalAsync(connection, transaction, targetId, cancellationToken)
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
                            if (!targetItem.IsActive)
                            {
                                throw new DomainException("TASK_ALREADY_CLOSED", $"Task '{targetItem.Title}' is already {targetItem.Status}.");
                            }
                            if ((action.ClearDueDate && action.DueDate is not null) || (action.ClearAssignee && action.AssigneeId is not null))
                            {
                                throw new DomainException("CONFLICTING_UPDATE", "An update cannot set and clear the same field.");
                            }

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

                    await SqliteTodoTaskStore.UpdateItemAsync(connection, transaction, targetItem, cancellationToken).ConfigureAwait(false);
                    await SqliteTodoTaskStore.ReplaceSubTasksAsync(connection, transaction, targetItem, cancellationToken).ConfigureAwait(false);
                    affectedIds.Add(targetId);
                }

                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

                var expectedPostUpdatedAt = workingItems.ToDictionary(kv => kv.Key, kv => kv.Value.UpdatedAt);
                var undoBatch = UndoBatch.Create(
                    description: $"Applied AI plan ({actionsToApply.Count} {(actionsToApply.Count == 1 ? "change" : "changes")})",
                    createdAt: now,
                    previousStates: preChangeSnapshots.Values,
                    createdTaskIds: createdTaskIds,
                    expectedCurrentUpdatedAt: expectedPostUpdatedAt);

                return new ApplyPlanResult(
                    plan.PlanId,
                    AppliedCount: actionsToApply.Count,
                    AffectedTaskIds: affectedIds.Distinct().ToList(),
                    UndoBatch: undoBatch);
            }
            catch
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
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

        await _context.ExecuteAsync(async connection =>
        {
            await using var transaction = SqliteConnectionContext.BeginImmediateTransaction(connection);

            try
            {
                // Optimistic concurrency guard: prevent Undo from silently clobbering newer updates (e.g., from LAN sync).
                foreach (var (taskId, expectedUpdatedAt) in batch.ExpectedCurrentUpdatedAt)
                {
                    var current = await SqliteTodoTaskStore
                        .GetByIdInternalAsync(connection, transaction, taskId, cancellationToken)
                        .ConfigureAwait(false);

                    if (current is not null && current.UpdatedAt != expectedUpdatedAt.ToUniversalTime())
                    {
                        throw new DomainException(
                            "UNDO_CONFLICT",
                            $"任务「{current.Title}」在此次操作后已被更新（例如收到协作成员进度同步），已中止撤回以避免覆盖最新进度。");
                    }
                }

                foreach (var createdId in batch.CreatedTaskIds)
                {
                    await SqliteTodoTaskStore.DeleteItemByIdInternalAsync(connection, transaction, createdId, cancellationToken)
                        .ConfigureAwait(false);
                }

                foreach (var previousState in batch.PreviousStates)
                {
                    await SqliteTodoTaskStore.UpsertItemInternalAsync(connection, transaction, previousState, cancellationToken)
                        .ConfigureAwait(false);
                }

                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }, cancellationToken).ConfigureAwait(false);

        _logger?.Information(
            "Restored UndoBatch {BatchId}: Restored={RestoredCount}, DeletedCreated={DeletedCount}",
            batch.BatchId,
            batch.PreviousStates.Count,
            batch.CreatedTaskIds.Count);
    }

    public async Task ApplySyncSnapshotAsync(
        IReadOnlyList<TeamMember> members,
        IReadOnlyList<TodoItem> tasksToUpsert,
        IReadOnlyList<Guid> taskIdsToDelete,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(members);
        ArgumentNullException.ThrowIfNull(tasksToUpsert);
        ArgumentNullException.ThrowIfNull(taskIdsToDelete);

        if (members.Count == 0 && tasksToUpsert.Count == 0 && taskIdsToDelete.Count == 0)
        {
            return;
        }

        await _context.ExecuteAsync(async connection =>
        {
            await using var transaction = SqliteConnectionContext.BeginImmediateTransaction(connection);

            try
            {
                foreach (var member in members)
                {
                    await SqliteTeamMemberStore
                        .UpsertTeamMemberInternalAsync(connection, transaction, member, cancellationToken)
                        .ConfigureAwait(false);
                }

                foreach (var task in tasksToUpsert)
                {
                    await SqliteTodoTaskStore
                        .UpsertItemInternalAsync(connection, transaction, task, cancellationToken)
                        .ConfigureAwait(false);
                }

                foreach (var deleteId in taskIdsToDelete)
                {
                    await SqliteTodoTaskStore
                        .DeleteItemByIdInternalAsync(connection, transaction, deleteId, cancellationToken)
                        .ConfigureAwait(false);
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

    private static async Task MarkPlanAppliedInTransactionAsync(
        SqliteConnection connection, SqliteTransaction transaction, Guid planId, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("@run_id", planId.ToString("D"));
        command.CommandText = "SELECT status FROM agent_runs WHERE run_id = @run_id";
        if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not string status)
        {
            // Programmatic callers can apply plans without persisting a review session.
            return;
        }

        if (status != "pending")
        {
            throw new DomainException("PLAN_ALREADY_RESOLVED", "This saved proposal was already resolved.");
        }

        command.Parameters.AddWithValue("@updated_at", now.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        command.CommandText = "UPDATE agent_runs SET status = 'applied', updated_at = @updated_at WHERE run_id = @run_id";
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task SavePendingAgentRunAsync(
        Guid runId,
        string planJson,
        string traceJson,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        await _context.ExecuteAsync(async connection =>
        {
            await using var transaction = SqliteConnectionContext.BeginImmediateTransaction(connection);
            try
            {
                var updatedIso = now.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

                // Retain full audit history instead of hard-deleting prior pending runs.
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

                await using (var insCmd = connection.CreateCommand())
                {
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

    public async Task<(Guid RunId, string PlanJson, string TraceJson)?> LoadLatestPendingAgentRunAsync(
        CancellationToken cancellationToken = default)
    {
        return await _context.ExecuteAsync(async connection =>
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
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return ((Guid, string, string)?)null;
            }

            return (Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.GetString(2));
        }, cancellationToken).ConfigureAwait(false);
    }

    public Task ClearPendingAgentRunsAsync(CancellationToken cancellationToken = default) =>
        MarkPendingAgentRunsAsync("dismissed", DateTimeOffset.UtcNow, cancellationToken);

    public async Task MarkPendingAgentRunsAsync(
        string finalStatus,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var normalizedStatus = string.IsNullOrWhiteSpace(finalStatus) ? "dismissed" : finalStatus.Trim().ToLowerInvariant();
        await _context.ExecuteAsync(async connection =>
        {
            await using var transaction = SqliteConnectionContext.BeginImmediateTransaction(connection);
            try
            {
                await using var cmd = connection.CreateCommand();
                cmd.Transaction = transaction;
                cmd.CommandText = """
                    UPDATE agent_runs
                    SET status = @status, updated_at = @updated_at
                    WHERE status = 'pending'
                    """;
                cmd.Parameters.AddWithValue("@status", normalizedStatus);
                cmd.Parameters.AddWithValue("@updated_at", now.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
                await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<Domain.Abstractions.PersistedAgentRun>> ListRecentRunsAsync(
        int limit = 20,
        CancellationToken cancellationToken = default)
    {
        var bounded = Math.Clamp(limit, 1, 200);
        return await _context.ExecuteAsync(async connection =>
        {
            var results = new List<Domain.Abstractions.PersistedAgentRun>();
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
                results.Add(new Domain.Abstractions.PersistedAgentRun(
                    RunId: Guid.Parse(reader.GetString(0)),
                    Status: reader.GetString(1),
                    PlanJson: reader.GetString(2),
                    TraceJson: reader.GetString(3),
                    UpdatedAt: DateTimeOffset.Parse(reader.GetString(4), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)));
            }

            return (IReadOnlyList<Domain.Abstractions.PersistedAgentRun>)results;
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<(IReadOnlyList<UndoBatch> UndoStack, IReadOnlyList<UndoBatch> RedoStack)> LoadUndoHistoryAsync(
        CancellationToken cancellationToken = default)
    {
        return await _context.ExecuteAsync(async connection =>
        {
            var undoList = new List<UndoBatch>();
            var redoList = new List<UndoBatch>();

            await using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                SELECT stack_kind, batch_json
                FROM undo_history
                ORDER BY stack_kind ASC, sort_order ASC
                """;

            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var kind = reader.GetString(0);
                var json = reader.GetString(1);
                var dto = JsonSerializer.Deserialize<PersistedUndoBatchDto>(json, JsonOptions);
                if (dto is null) continue;

                var batch = UndoBatch.Create(
                    dto.Description,
                    dto.CreatedAt,
                    previousStates: dto.PreviousStates.Select(ToTodoItem),
                    createdTaskIds: dto.CreatedTaskIds,
                    expectedCurrentUpdatedAt: dto.ExpectedCurrentUpdatedAt,
                    batchId: dto.BatchId);

                if (string.Equals(kind, "redo", StringComparison.OrdinalIgnoreCase))
                {
                    redoList.Add(batch);
                }
                else
                {
                    undoList.Add(batch);
                }
            }

            return ((IReadOnlyList<UndoBatch>)undoList, (IReadOnlyList<UndoBatch>)redoList);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task SaveUndoHistoryAsync(
        IReadOnlyList<UndoBatch> undoStack,
        IReadOnlyList<UndoBatch> redoStack,
        CancellationToken cancellationToken = default)
    {
        await _context.ExecuteAsync(async connection =>
        {
            await using var transaction = SqliteConnectionContext.BeginImmediateTransaction(connection);
            try
            {
                // Compute incremental diff against existing entry_id keys to avoid full-table write amplification.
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

                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }, cancellationToken).ConfigureAwait(false);
    }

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
        item.Id,
        item.Title,
        item.Notes,
        item.Status,
        item.Priority,
        item.DueDate,
        [.. item.Tags],
        item.SubTasks.Select(s => new PersistedSubTaskDto(s.Id, s.Title, s.IsCompleted, s.SortOrder)).ToList(),
        item.CreatedAt,
        item.UpdatedAt,
        item.CompletedAt,
        item.AssigneeId,
        item.AssigneeName,
        item.AssignedById,
        item.AssignedByName);

    private static TodoItem ToTodoItem(PersistedTodoItemDto dto) => TodoItem.Rehydrate(
        dto.Id,
        dto.Title,
        dto.Notes,
        dto.Status,
        dto.Priority,
        dto.DueDate,
        dto.Tags,
        dto.SubTasks.Select(s => SubTaskItem.Rehydrate(s.Id, s.Title, s.IsCompleted, s.SortOrder)),
        dto.CreatedAt,
        dto.UpdatedAt,
        dto.CompletedAt,
        dto.AssigneeId,
        dto.AssigneeName,
        dto.AssignedById,
        dto.AssignedByName);

    private sealed record PersistedSubTaskDto(Guid Id, string Title, bool IsCompleted, int SortOrder);

    private sealed record PersistedTodoItemDto(
        Guid Id,
        string Title,
        string Notes,
        TodoStatus Status,
        TodoPriority Priority,
        DateOnly? DueDate,
        List<string> Tags,
        List<PersistedSubTaskDto> SubTasks,
        DateTimeOffset CreatedAt,
        DateTimeOffset UpdatedAt,
        DateTimeOffset? CompletedAt,
        Guid? AssigneeId,
        string? AssigneeName,
        Guid? AssignedById,
        string? AssignedByName);

    private sealed record PersistedUndoBatchDto(
        Guid BatchId,
        string Description,
        DateTimeOffset CreatedAt,
        List<PersistedTodoItemDto> PreviousStates,
        List<Guid> CreatedTaskIds,
        Dictionary<Guid, DateTimeOffset> ExpectedCurrentUpdatedAt);
}
