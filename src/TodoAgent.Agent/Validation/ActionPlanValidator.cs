using System.Text.Json;
using TodoAgent.Domain.Abstractions;
using TodoAgent.Domain.Agent;
using TodoAgent.Domain.Models;
using TodoAgent.Domain.Team;
using TodoAgent.Domain.Validation;

namespace TodoAgent.Agent.Validation;

public sealed record ActionPlanGuardOptions(
    int MaxActionsPerPlan = 10,
    int MaxArchiveActionsPerPlan = 5,
    int MaxSubTasksPerSplit = 8);

public sealed record ActionPlanValidationResult(
    bool IsValid,
    AgentActionPlan? Plan,
    IReadOnlyList<string> Errors)
{
    public static ActionPlanValidationResult Success(AgentActionPlan plan) => new(true, plan, []);

    public static ActionPlanValidationResult Failure(IReadOnlyList<string> errors) => new(false, null, errors);
}

/// <summary>
/// Deterministic validation gate between raw LLM JSON output and the human-in-the-loop Diff card.
/// Blocks malformed JSON, hallucinated Task/Assignee IDs, illegal transitions, duplicate creates, and bulk caps.
/// </summary>
public sealed class ActionPlanValidator
{
    private readonly ITodoReadRepository _readRepository;
    private readonly ActionPlanGuardOptions _options;
    private readonly TimeProvider _timeProvider;

    public ActionPlanValidator(
        ITodoReadRepository readRepository,
        ActionPlanGuardOptions? options = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(readRepository);
        _readRepository = readRepository;
        _options = options ?? new ActionPlanGuardOptions();
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<ActionPlanValidationResult> ValidateAsync(
        string? rawContent,
        CancellationToken cancellationToken = default,
        TeamMember? delegatingLeader = null)
    {
        if (string.IsNullOrWhiteSpace(rawContent))
        {
            return ActionPlanValidationResult.Failure(["Model returned empty content instead of a JSON ActionPlan."]);
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(ExtractJsonObject(rawContent));
        }
        catch (JsonException ex)
        {
            return ActionPlanValidationResult.Failure([$"Invalid JSON syntax: {ex.Message}"]);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return ActionPlanValidationResult.Failure(["Root JSON element must be an object with 'summary' and 'actions'."]);
            }

            var errors = new List<string>();
            var summary = root.TryGetProperty("summary", out var summaryEl) && summaryEl.ValueKind == JsonValueKind.String
                ? summaryEl.GetString()?.Trim() ?? string.Empty
                : string.Empty;
            if (string.IsNullOrWhiteSpace(summary))
            {
                errors.Add("Missing non-empty 'summary' string in ActionPlan.");
            }

            if (!root.TryGetProperty("actions", out var actionsEl) || actionsEl.ValueKind != JsonValueKind.Array)
            {
                errors.Add("Missing 'actions' array in ActionPlan.");
                return ActionPlanValidationResult.Failure(errors);
            }

            var actionCount = actionsEl.GetArrayLength();
            if (actionCount > _options.MaxActionsPerPlan)
            {
                errors.Add($"Plan contains {actionCount} actions, exceeding the safety limit of {_options.MaxActionsPerPlan} actions per batch.");
                return ActionPlanValidationResult.Failure(errors);
            }

            // Pass 1: parse candidate actions and gather referenced task IDs.
            var parsedCandidates = new List<(int Index, ProposedAction Action)>(actionCount);
            var referencedIds = new HashSet<Guid>();
            var archiveCount = 0;

            var idx = 0;
            foreach (var actionEl in actionsEl.EnumerateArray())
            {
                var actionErrors = new List<string>();
                var candidate = ActionPlanJsonParser.ParseAction(actionEl, idx, _options, actionErrors);
                if (actionErrors.Count > 0)
                {
                    errors.AddRange(actionErrors);
                }
                else if (candidate is not null)
                {
                    if (candidate.Type == ProposedActionType.Archive)
                    {
                        archiveCount++;
                    }

                    if (candidate.TargetTaskId is { } tid)
                    {
                        referencedIds.Add(tid);
                    }

                    parsedCandidates.Add((idx, candidate));
                }

                idx++;
            }

            if (archiveCount > _options.MaxArchiveActionsPerPlan)
            {
                errors.Add($"Plan proposes {archiveCount} Archive actions, exceeding the bulk safety limit of {_options.MaxArchiveActionsPerPlan}.");
            }

            // Pass 2: verify referenced tasks, assignees, idempotency, and sequential transitions.
            var existingMap = referencedIds.Count == 0
                ? new Dictionary<Guid, TodoItem>()
                : (await _readRepository.GetByIdsAsync(referencedIds, cancellationToken).ConfigureAwait(false))
                    .ToDictionary(item => item.Id);

            var (membersById, membersByName) = await LoadTeamLookupAsync(parsedCandidates, cancellationToken).ConfigureAwait(false);
            var seenCreateTitles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var validatedActions = new List<ProposedAction>(parsedCandidates.Count);
            var plannedStateByTask = new Dictionary<Guid, PlannedTaskState>();

            foreach (var (actionIdx, rawCandidate) in parsedCandidates)
            {
                if (!TryResolveAssignee(rawCandidate, actionIdx, membersById, membersByName, delegatingLeader, errors, out var candidate))
                {
                    continue;
                }

                if (!candidate.RequiresTargetTask)
                {
                    var normalizedTitle = candidate.Title?.Trim() ?? string.Empty;
                    if (!string.IsNullOrEmpty(normalizedTitle))
                    {
                        if (!seenCreateTitles.Add(normalizedTitle))
                        {
                            errors.Add($"actions[{actionIdx}]: Duplicate Create action for title '{normalizedTitle}' within the same plan.");
                            continue;
                        }

                        if (await _readRepository.HasActiveTitleAsync(normalizedTitle, cancellationToken).ConfigureAwait(false))
                        {
                            errors.Add($"actions[{actionIdx}]: Active task '{normalizedTitle}' already exists (idempotency guard prevents duplicate creation).");
                            continue;
                        }
                    }

                    validatedActions.Add(candidate);
                    continue;
                }

                var targetId = candidate.TargetTaskId!.Value;
                if (!existingMap.TryGetValue(targetId, out var existing))
                {
                    errors.Add($"actions[{actionIdx}]: TargetTaskId '{targetId}' does not exist in the task database (possible hallucination).");
                    continue;
                }

                if (!plannedStateByTask.TryGetValue(targetId, out var taskState))
                {
                    taskState = new PlannedTaskState(existing.Status);
                    plannedStateByTask[targetId] = taskState;
                }

                if (!ValidateTaskTransition(candidate, existing, taskState, actionIdx, errors))
                {
                    continue;
                }

                validatedActions.Add(candidate with
                {
                    TargetTaskTitleSnapshot = existing.Title,
                    ExpectedUpdatedAt = existing.UpdatedAt,
                });
            }

            if (errors.Count > 0)
            {
                return ActionPlanValidationResult.Failure(errors);
            }

            return ActionPlanValidationResult.Success(new AgentActionPlan(
                PlanId: Guid.NewGuid(),
                Summary: summary,
                Actions: validatedActions,
                CreatedAt: _timeProvider.GetUtcNow()));
        }
    }

    internal static string ExtractJsonObject(string raw) => ActionPlanJsonParser.ExtractJsonObject(raw);

    private async Task<(Dictionary<Guid, TeamMember> ById, Dictionary<string, TeamMember> ByName)> LoadTeamLookupAsync(
        List<(int Index, ProposedAction Action)> candidates, CancellationToken cancellationToken)
    {
        var byId = new Dictionary<Guid, TeamMember>();
        var byName = new Dictionary<string, TeamMember>(StringComparer.OrdinalIgnoreCase);
        if (!candidates.Any(c => c.Action.AssigneeId is not null || !string.IsNullOrWhiteSpace(c.Action.AssigneeNameSnapshot)))
        {
            return (byId, byName);
        }

        foreach (var member in await _readRepository.ListTeamMembersAsync(activeOnly: true, cancellationToken).ConfigureAwait(false))
        {
            byId[member.Id] = member;
            byName[member.Name] = member;
        }

        return (byId, byName);
    }

    private static bool TryResolveAssignee(
        ProposedAction candidate,
        int actionIdx,
        Dictionary<Guid, TeamMember> membersById,
        Dictionary<string, TeamMember> membersByName,
        TeamMember? delegatingLeader,
        List<string> errors,
        out ProposedAction resolved)
    {
        resolved = candidate;
        TeamMember? matched = null;

        if (candidate.AssigneeId is { } requestedId)
        {
            if (!membersById.TryGetValue(requestedId, out matched))
            {
                errors.Add($"actions[{actionIdx}]: AssigneeId '{requestedId}' does not exist in team_members (possible hallucination).");
                return false;
            }
        }
        else if (!string.IsNullOrWhiteSpace(candidate.AssigneeNameSnapshot))
        {
            if (!membersByName.TryGetValue(candidate.AssigneeNameSnapshot.Trim(), out matched))
            {
                errors.Add($"actions[{actionIdx}]: AssigneeName '{candidate.AssigneeNameSnapshot}' does not match any active team member.");
                return false;
            }
        }

        if (matched is not null)
        {
            resolved = candidate with
            {
                AssigneeId = matched.Id,
                AssigneeNameSnapshot = matched.Name,
                AssignedById = delegatingLeader?.Id ?? candidate.AssignedById,
                AssignedByNameSnapshot = delegatingLeader?.Name ?? candidate.AssignedByNameSnapshot,
            };
        }

        return true;
    }

    private static bool ValidateTaskTransition(
        ProposedAction candidate, TodoItem existing, PlannedTaskState taskState, int actionIdx, List<string> errors)
    {
        if (taskState.ArchivedInPlan)
        {
            errors.Add($"actions[{actionIdx}]: Task '{existing.Title}' is already scheduled to be Archived earlier in this plan; cannot also apply {candidate.Type}.");
            return false;
        }

        switch (candidate.Type)
        {
            case ProposedActionType.Complete:
                if (taskState.CompletedInPlan)
                {
                    errors.Add($"actions[{actionIdx}]: Task '{existing.Title}' is already scheduled to be Completed earlier in this plan.");
                    return false;
                }

                if (taskState.EffectiveStatus == TodoStatus.Completed)
                {
                    errors.Add($"actions[{actionIdx}]: Task '{existing.Title}' is already Completed.");
                    return false;
                }

                if (!TodoItem.CanTransition(taskState.EffectiveStatus, TodoStatus.Completed))
                {
                    errors.Add($"actions[{actionIdx}]: Task '{existing.Title}' cannot transition from {taskState.EffectiveStatus} to Completed.");
                    return false;
                }

                taskState.EffectiveStatus = TodoStatus.Completed;
                taskState.CompletedInPlan = true;
                return true;

            case ProposedActionType.Archive:
                if (taskState.EffectiveStatus == TodoStatus.Archived)
                {
                    errors.Add($"actions[{actionIdx}]: Task '{existing.Title}' is already Archived.");
                    return false;
                }

                taskState.EffectiveStatus = TodoStatus.Archived;
                taskState.ArchivedInPlan = true;
                return true;

            case ProposedActionType.Update:
                if (taskState.EffectiveStatus is TodoStatus.Completed or TodoStatus.Archived)
                {
                    errors.Add($"actions[{actionIdx}]: Task '{existing.Title}' is already {taskState.EffectiveStatus}; cannot Update it.");
                    return false;
                }

                return true;

            case ProposedActionType.SplitSubtasks:
                if (taskState.CompletedInPlan)
                {
                    errors.Add($"actions[{actionIdx}]: Task '{existing.Title}' is already scheduled to be Completed earlier in this plan; cannot also SplitSubtasks.");
                    return false;
                }

                var addCount = candidate.SubTaskTitles?.Count ?? 0;
                var cumulativeAdded = taskState.CumulativeAddedSubTasks + addCount;
                if (existing.SubTasks.Count + cumulativeAdded > DomainRules.MaxSubTaskCount)
                {
                    errors.Add($"actions[{actionIdx}]: Adding {addCount} subtasks (cumulative {cumulativeAdded}) to '{existing.Title}' exceeds max subtask limit {DomainRules.MaxSubTaskCount}.");
                    return false;
                }

                taskState.CumulativeAddedSubTasks = cumulativeAdded;
                return true;

            default:
                return true;
        }
    }

    private sealed class PlannedTaskState(TodoStatus initialStatus)
    {
        public TodoStatus EffectiveStatus { get; set; } = initialStatus;
        public bool CompletedInPlan { get; set; }
        public bool ArchivedInPlan { get; set; }
        public int CumulativeAddedSubTasks { get; set; }
    }
}
