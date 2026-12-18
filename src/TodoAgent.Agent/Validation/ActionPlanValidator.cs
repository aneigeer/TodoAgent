using System.Globalization;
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
/// Blocks malformed JSON, hallucinated Task IDs, illegal dates, no-op mutations, and unsafe bulk operations.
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

        var jsonText = ExtractJsonObject(rawContent);
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(jsonText);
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
                errors.Add(
                    $"Plan contains {actionCount} actions, exceeding the safety limit of {_options.MaxActionsPerPlan} actions per batch.");
                return ActionPlanValidationResult.Failure(errors);
            }

            // First pass: parse candidate actions & collect referenced task IDs for batch existence lookup.
            var parsedCandidates = new List<(int Index, ProposedAction Action)>(actionCount);
            var referencedIds = new HashSet<Guid>();
            var archiveCount = 0;

            var idx = 0;
            foreach (var actionEl in actionsEl.EnumerateArray())
            {
                var actionErrors = new List<string>();
                var candidate = ParseSingleAction(actionEl, idx, actionErrors);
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
                errors.Add(
                    $"Plan proposes {archiveCount} Archive actions, exceeding the bulk safety limit of {_options.MaxArchiveActionsPerPlan}.");
            }

            // Second pass: verify every referenced Task ID and Assignee exists in SQLite & validate domain transitions.
            var existingMap = referencedIds.Count == 0
                ? new Dictionary<Guid, TodoItem>()
                : (await _readRepository.GetByIdsAsync(referencedIds, cancellationToken).ConfigureAwait(false))
                    .ToDictionary(item => item.Id);

            var needsTeamLookup = parsedCandidates.Any(c =>
                c.Action.AssigneeId is not null || !string.IsNullOrWhiteSpace(c.Action.AssigneeNameSnapshot));
            var membersById = new Dictionary<Guid, TeamMember>();
            var membersByName = new Dictionary<string, TeamMember>(StringComparer.OrdinalIgnoreCase);
            if (needsTeamLookup)
            {
                var teamMembers = await _readRepository
                    .ListTeamMembersAsync(activeOnly: true, cancellationToken)
                    .ConfigureAwait(false);
                foreach (var m in teamMembers)
                {
                    membersById[m.Id] = m;
                    membersByName[m.Name] = m;
                }
            }

            // Preload active task titles only when the plan proposes Create actions (idempotency guard against duplicate creates).
            var existingActiveTitles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (parsedCandidates.Any(c => !c.Action.RequiresTargetTask))
            {
                var activeTasks = await _readRepository
                    .QueryAsync(new TodoQuery(view: TodoViewFilter.All, limit: 200), DomainRules.GetLocalToday(_timeProvider), cancellationToken)
                    .ConfigureAwait(false);
                foreach (var activeTask in activeTasks)
                {
                    if (activeTask.IsActive && !string.IsNullOrWhiteSpace(activeTask.Title))
                    {
                        existingActiveTitles.Add(activeTask.Title.Trim());
                    }
                }
            }

            var seenCreateTitles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var validatedActions = new List<ProposedAction>(parsedCandidates.Count);
            var plannedStateByTask = new Dictionary<Guid, PlannedTaskState>();
            foreach (var (actionIdx, rawCandidate) in parsedCandidates)
            {
                var candidate = rawCandidate;

                if (candidate.AssigneeId is { } requestedAssigneeId)
                {
                    if (!membersById.TryGetValue(requestedAssigneeId, out var matchedMember))
                    {
                        errors.Add($"actions[{actionIdx}]: AssigneeId '{requestedAssigneeId}' does not exist in team_members (possible hallucination).");
                        continue;
                    }

                    candidate = candidate with
                    {
                        AssigneeId = matchedMember.Id,
                        AssigneeNameSnapshot = matchedMember.Name,
                        AssignedById = delegatingLeader?.Id ?? candidate.AssignedById,
                        AssignedByNameSnapshot = delegatingLeader?.Name ?? candidate.AssignedByNameSnapshot,
                    };
                }
                else if (!string.IsNullOrWhiteSpace(candidate.AssigneeNameSnapshot))
                {
                    if (!membersByName.TryGetValue(candidate.AssigneeNameSnapshot.Trim(), out var matchedByName))
                    {
                        errors.Add($"actions[{actionIdx}]: AssigneeName '{candidate.AssigneeNameSnapshot}' does not match any active team member.");
                        continue;
                    }

                    candidate = candidate with
                    {
                        AssigneeId = matchedByName.Id,
                        AssigneeNameSnapshot = matchedByName.Name,
                        AssignedById = delegatingLeader?.Id ?? candidate.AssignedById,
                        AssignedByNameSnapshot = delegatingLeader?.Name ?? candidate.AssignedByNameSnapshot,
                    };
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

                        if (existingActiveTitles.Contains(normalizedTitle))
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

                if (taskState.ArchivedInPlan)
                {
                    errors.Add($"actions[{actionIdx}]: Task '{existing.Title}' is already scheduled to be Archived earlier in this plan; cannot also apply {candidate.Type}.");
                    continue;
                }

                if (candidate.Type == ProposedActionType.Complete)
                {
                    if (taskState.CompletedInPlan)
                    {
                        errors.Add($"actions[{actionIdx}]: Task '{existing.Title}' is already scheduled to be Completed earlier in this plan.");
                        continue;
                    }

                    if (taskState.EffectiveStatus == TodoStatus.Completed)
                    {
                        errors.Add($"actions[{actionIdx}]: Task '{existing.Title}' is already Completed.");
                        continue;
                    }

                    if (!TodoItem.CanTransition(taskState.EffectiveStatus, TodoStatus.Completed))
                    {
                        errors.Add($"actions[{actionIdx}]: Task '{existing.Title}' cannot transition from {taskState.EffectiveStatus} to Completed.");
                        continue;
                    }

                    taskState.EffectiveStatus = TodoStatus.Completed;
                    taskState.CompletedInPlan = true;
                }
                else if (candidate.Type == ProposedActionType.Archive)
                {
                    if (taskState.EffectiveStatus == TodoStatus.Archived)
                    {
                        errors.Add($"actions[{actionIdx}]: Task '{existing.Title}' is already Archived.");
                        continue;
                    }

                    taskState.EffectiveStatus = TodoStatus.Archived;
                    taskState.ArchivedInPlan = true;
                }
                else if (candidate.Type == ProposedActionType.Update)
                {
                    if (taskState.CompletedInPlan)
                    {
                        errors.Add($"actions[{actionIdx}]: Task '{existing.Title}' is already scheduled to be Completed earlier in this plan; cannot also Update it.");
                        continue;
                    }
                }
                else if (candidate.Type == ProposedActionType.SplitSubtasks)
                {
                    if (taskState.CompletedInPlan)
                    {
                        errors.Add($"actions[{actionIdx}]: Task '{existing.Title}' is already scheduled to be Completed earlier in this plan; cannot also SplitSubtasks.");
                        continue;
                    }

                    var addCount = candidate.SubTaskTitles?.Count ?? 0;
                    var cumulativeAdded = taskState.CumulativeAddedSubTasks + addCount;
                    if (existing.SubTasks.Count + cumulativeAdded > DomainRules.MaxSubTaskCount)
                    {
                        errors.Add(
                            $"actions[{actionIdx}]: Adding {addCount} subtasks (cumulative {cumulativeAdded}) to '{existing.Title}' exceeds max subtask limit {DomainRules.MaxSubTaskCount}.");
                        continue;
                    }

                    taskState.CumulativeAddedSubTasks = cumulativeAdded;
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

            var plan = new AgentActionPlan(
                PlanId: Guid.NewGuid(),
                Summary: summary,
                Actions: validatedActions,
                CreatedAt: _timeProvider.GetUtcNow());

            return ActionPlanValidationResult.Success(plan);
        }
    }

    private ProposedAction? ParseSingleAction(JsonElement el, int index, List<string> errors)
    {
        if (el.ValueKind != JsonValueKind.Object)
        {
            errors.Add($"actions[{index}]: Must be a JSON object.");
            return null;
        }

        if (!el.TryGetProperty("type", out var typeEl)
            || typeEl.ValueKind != JsonValueKind.String
            || !Enum.TryParse<ProposedActionType>(typeEl.GetString(), ignoreCase: true, out var actionType))
        {
            errors.Add($"actions[{index}]: Invalid or missing 'type'. Allowed: Create, Update, Complete, Archive, SplitSubtasks.");
            return null;
        }

        Guid? targetTaskId = null;
        if (el.TryGetProperty("targetTaskId", out var tidEl) && tidEl.ValueKind != JsonValueKind.Null)
        {
            if (tidEl.ValueKind != JsonValueKind.String || !Guid.TryParse(tidEl.GetString(), out var parsedGuid) || parsedGuid == Guid.Empty)
            {
                errors.Add($"actions[{index}]: 'targetTaskId' must be a valid non-empty GUID.");
                return null;
            }

            targetTaskId = parsedGuid;
        }

        if (actionType == ProposedActionType.Create && targetTaskId is not null)
        {
            errors.Add($"actions[{index}]: Create action must not specify 'targetTaskId'.");
        }
        else if (actionType != ProposedActionType.Create && targetTaskId is null)
        {
            errors.Add($"actions[{index}]: {actionType} action requires a valid 'targetTaskId'.");
        }

        var title = ReadOptionalString(el, "title");
        var notes = ReadOptionalString(el, "notes");
        var rationale = ReadOptionalString(el, "rationale") ?? string.Empty;
        var clearDueDate = el.TryGetProperty("clearDueDate", out var clearEl) && clearEl.ValueKind == JsonValueKind.True;
        var clearAssignee = el.TryGetProperty("clearAssignee", out var clearAsgEl) && clearAsgEl.ValueKind == JsonValueKind.True;
        var assigneeName = ReadOptionalString(el, "assigneeName");

        Guid? assigneeId = null;
        if (el.TryGetProperty("assigneeId", out var asgIdEl) && asgIdEl.ValueKind != JsonValueKind.Null)
        {
            if (asgIdEl.ValueKind != JsonValueKind.String
                || !Guid.TryParse(asgIdEl.GetString(), out var parsedAsgId)
                || parsedAsgId == Guid.Empty)
            {
                errors.Add($"actions[{index}]: 'assigneeId' must be a valid non-empty GUID.");
            }
            else
            {
                assigneeId = parsedAsgId;
            }
        }

        TodoPriority? priority = null;
        if (el.TryGetProperty("priority", out var prioEl) && prioEl.ValueKind != JsonValueKind.Null)
        {
            if (prioEl.ValueKind != JsonValueKind.String
                || !Enum.TryParse<TodoPriority>(prioEl.GetString(), ignoreCase: true, out var parsedPriority))
            {
                errors.Add($"actions[{index}]: Invalid 'priority'. Allowed: Low, Medium, High, Urgent.");
            }
            else
            {
                priority = parsedPriority;
            }
        }

        DateOnly? dueDate = null;
        if (el.TryGetProperty("dueDate", out var dueEl) && dueEl.ValueKind != JsonValueKind.Null)
        {
            var rawDue = dueEl.ValueKind == JsonValueKind.String ? dueEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(rawDue)
                || !DateOnly.TryParseExact(rawDue, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedDate))
            {
                errors.Add($"actions[{index}]: Invalid 'dueDate' '{rawDue}'. Expected ISO format YYYY-MM-DD.");
            }
            else
            {
                try
                {
                    dueDate = DomainRules.ValidateDueDate(parsedDate);
                }
                catch (DomainException ex)
                {
                    errors.Add($"actions[{index}]: {ex.Message}");
                }
            }
        }

        IReadOnlyList<string>? tags = null;
        if (el.TryGetProperty("tags", out var tagsEl) && tagsEl.ValueKind != JsonValueKind.Null)
        {
            if (tagsEl.ValueKind != JsonValueKind.Array)
            {
                errors.Add($"actions[{index}]: 'tags' must be an array of strings.");
            }
            else
            {
                var rawTags = tagsEl.EnumerateArray()
                    .Where(item => item.ValueKind == JsonValueKind.String)
                    .Select(item => item.GetString() ?? string.Empty)
                    .ToList();
                try
                {
                    tags = DomainRules.NormalizeAndValidateTags(rawTags);
                }
                catch (DomainException ex)
                {
                    errors.Add($"actions[{index}]: {ex.Message}");
                }
            }
        }

        IReadOnlyList<string>? subTaskTitles = null;
        if (el.TryGetProperty("subTaskTitles", out var subEl) && subEl.ValueKind != JsonValueKind.Null)
        {
            if (subEl.ValueKind != JsonValueKind.Array)
            {
                errors.Add($"actions[{index}]: 'subTaskTitles' must be an array of strings.");
            }
            else
            {
                var list = new List<string>();
                foreach (var item in subEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String)
                    {
                        errors.Add($"actions[{index}]: Every subtask title must be a string.");
                        continue;
                    }

                    try
                    {
                        list.Add(DomainRules.NormalizeAndValidateSubTaskTitle(item.GetString()));
                    }
                    catch (DomainException ex)
                    {
                        errors.Add($"actions[{index}]: {ex.Message}");
                    }
                }

                subTaskTitles = list;
            }
        }

        // Field-level checks per action type.
        if (actionType == ProposedActionType.Create)
        {
            try
            {
                title = DomainRules.NormalizeAndValidateTitle(title);
            }
            catch (DomainException ex)
            {
                errors.Add($"actions[{index}]: {ex.Message}");
            }
        }
        else if (title is not null)
        {
            try
            {
                title = DomainRules.NormalizeAndValidateTitle(title);
            }
            catch (DomainException ex)
            {
                errors.Add($"actions[{index}]: {ex.Message}");
            }
        }

        if (notes is not null)
        {
            try
            {
                notes = DomainRules.NormalizeAndValidateNotes(notes);
                if (notes.Length > DomainRules.MaxAgentNotesLength)
                {
                    errors.Add($"actions[{index}]: Notes cannot exceed {DomainRules.MaxAgentNotesLength} characters.");
                }
            }
            catch (DomainException ex)
            {
                errors.Add($"actions[{index}]: {ex.Message}");
            }
        }

        if (actionType == ProposedActionType.SplitSubtasks)
        {
            if (subTaskTitles is null || subTaskTitles.Count == 0)
            {
                errors.Add($"actions[{index}]: SplitSubtasks requires at least 1 subtask in 'subTaskTitles'.");
            }
            else if (subTaskTitles.Count > _options.MaxSubTasksPerSplit)
            {
                errors.Add($"actions[{index}]: SplitSubtasks cannot add more than {_options.MaxSubTasksPerSplit} subtasks at once.");
            }
        }

        var proposed = new ProposedAction
        {
            Type = actionType,
            TargetTaskId = targetTaskId,
            Title = title,
            Notes = notes,
            Priority = priority,
            DueDate = dueDate,
            ClearDueDate = clearDueDate,
            Tags = tags,
            SubTaskTitles = subTaskTitles,
            AssigneeId = assigneeId,
            AssigneeNameSnapshot = assigneeName,
            ClearAssignee = clearAssignee,
            Rationale = rationale,
        };

        if (actionType == ProposedActionType.Update && !proposed.HasUpdatePayload)
        {
            errors.Add($"actions[{index}]: Update action must modify at least one field (title, notes, priority, dueDate, clearDueDate, or tags).");
        }

        return errors.Count == 0 ? proposed : null;
    }

    private static string? ReadOptionalString(JsonElement el, string propertyName)
    {
        if (!el.TryGetProperty(propertyName, out var prop) || prop.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        return prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;
    }

    internal static string ExtractJsonObject(string raw)
    {
        var trimmed = raw.Trim();

        // Strip Markdown ```json ... ``` fences if present.
        if (trimmed.StartsWith("```", StringComparison.Ordinal))
        {
            var firstNewline = trimmed.IndexOf('\n');
            var lastFence = trimmed.LastIndexOf("```", StringComparison.Ordinal);
            if (firstNewline >= 0 && lastFence > firstNewline)
            {
                trimmed = trimmed[(firstNewline + 1)..lastFence].Trim();
            }
        }

        var firstBrace = trimmed.IndexOf('{');
        var lastBrace = trimmed.LastIndexOf('}');
        if (firstBrace >= 0 && lastBrace > firstBrace)
        {
            return trimmed[firstBrace..(lastBrace + 1)];
        }

        return trimmed;
    }

    private sealed class PlannedTaskState(TodoStatus initialStatus)
    {
        public TodoStatus EffectiveStatus { get; set; } = initialStatus;

        public bool CompletedInPlan { get; set; }

        public bool ArchivedInPlan { get; set; }

        public int CumulativeAddedSubTasks { get; set; }
    }
}
