using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.Sqlite;
using Serilog;
using TodoAgent.Domain.Agent;
using TodoAgent.Domain.Models;
using TodoAgent.Domain.Team;
using TodoAgent.Domain.Undo;
using TodoAgent.Domain.Validation;

namespace TodoAgent.Infrastructure.Persistence;

/// <summary>
/// Executes atomic BEGIN IMMEDIATE multi-entity SQLite transactions for AI action plan application,
/// optimistic-concurrency-checked Undo/Redo restoration, and LAN sync snapshots.
/// </summary>
internal sealed class SqlitePlanTransactionStore(SqliteConnectionContext context, ILogger? logger = null)
{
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

        var result = await context.WriteAsync(async (connection, transaction) =>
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

                    if (await SqliteTaskQueries.HasActiveTitleAsync(connection, transaction, created.Title, cancellationToken).ConfigureAwait(false))
                    {
                        throw new DomainException("DUPLICATE_TASK_TITLE", $"Active task '{created.Title}' already exists.");
                    }

                    await SqliteTodoTaskStore.SaveAsync(connection, transaction, created,
                        SqliteTodoTaskStore.WriteMode.Insert, cancellationToken).ConfigureAwait(false);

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
                    var dbItem = await SqliteTaskRows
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

                ApplyMutation(targetItem, action, now);

                await SqliteTodoTaskStore.SaveAsync(connection, transaction, targetItem,
                    SqliteTodoTaskStore.WriteMode.Update, cancellationToken).ConfigureAwait(false);
                affectedIds.Add(targetId);
            }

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
        }, cancellationToken).ConfigureAwait(false);

        sw.Stop();
        logger?.Information("Applied AI plan {PlanId} with {Count} actions in {ElapsedMs}ms",
            plan.PlanId, result.AppliedCount, sw.ElapsedMilliseconds);
        return result;
    }

    public async Task RestoreUndoBatchAsync(UndoBatch batch, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(batch);
        if (batch.IsEmpty)
        {
            return;
        }

        await context.WriteAsync(async (connection, transaction) =>
        {
            foreach (var (taskId, expectedUpdatedAt) in batch.ExpectedCurrentUpdatedAt)
            {
                var current = await SqliteTaskRows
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
                await SqliteTodoTaskStore.SaveAsync(connection, transaction, previousState,
                    SqliteTodoTaskStore.WriteMode.Upsert, cancellationToken).ConfigureAwait(false);
            }
        }, cancellationToken).ConfigureAwait(false);

        logger?.Information("Restored UndoBatch {BatchId}: Restored={RestoredCount}, DeletedCreated={DeletedCount}",
            batch.BatchId, batch.PreviousStates.Count, batch.CreatedTaskIds.Count);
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

        await context.WriteAsync(async (connection, transaction) =>
        {
            foreach (var member in members)
            {
                await SqliteTeamMemberStore
                    .UpsertTeamMemberInternalAsync(connection, transaction, member, cancellationToken)
                    .ConfigureAwait(false);
            }

            foreach (var task in tasksToUpsert)
            {
                await SqliteTodoTaskStore.SaveAsync(connection, transaction, task,
                    SqliteTodoTaskStore.WriteMode.Upsert, cancellationToken).ConfigureAwait(false);
            }

            foreach (var deleteId in taskIdsToDelete)
            {
                await SqliteTodoTaskStore
                    .DeleteItemByIdInternalAsync(connection, transaction, deleteId, cancellationToken)
                    .ConfigureAwait(false);
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    private static void ApplyMutation(TodoItem targetItem, ProposedAction action, DateTimeOffset now)
    {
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
                    throw new DomainException("SUBTASKS_REQUIRED", "SplitSubtasks action requires at least one subtask title.");
                }

                targetItem.AddSubTasks(action.SubTaskTitles, now);
                break;

            default:
                throw new DomainException("UNSUPPORTED_ACTION_TYPE", $"Unsupported action type '{action.Type}'.");
        }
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
}
