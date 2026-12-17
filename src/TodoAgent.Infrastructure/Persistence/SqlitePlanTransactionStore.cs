using System.Diagnostics;
using Microsoft.Data.Sqlite;
using Serilog;
using TodoAgent.Domain.Agent;
using TodoAgent.Domain.Models;
using TodoAgent.Domain.Team;
using TodoAgent.Domain.Undo;
using TodoAgent.Domain.Validation;

namespace TodoAgent.Infrastructure.Persistence;

/// <summary>
/// Executes atomic multi-entity SQLite transactions: AI action plan application,
/// undo batch restoration, and LAN sync snapshot application.
/// </summary>
internal sealed class SqlitePlanTransactionStore
{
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
            await using var transaction = (SqliteTransaction)await connection
                .BeginTransactionAsync(cancellationToken)
                .ConfigureAwait(false);

            try
            {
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
            await using var transaction = (SqliteTransaction)await connection
                .BeginTransactionAsync(cancellationToken)
                .ConfigureAwait(false);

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
}
