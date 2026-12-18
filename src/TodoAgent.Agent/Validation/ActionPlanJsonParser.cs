using System.Globalization;
using System.Text.Json;
using TodoAgent.Domain.Agent;
using TodoAgent.Domain.Models;
using TodoAgent.Domain.Validation;

namespace TodoAgent.Agent.Validation;

/// <summary>
/// Parses raw LLM JSON output into candidate <see cref="ProposedAction"/> instances and validates field formats.
/// </summary>
internal static class ActionPlanJsonParser
{
    public static ProposedAction? ParseAction(
        JsonElement el, int index, ActionPlanGuardOptions options, List<string> errors)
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

        if (!TryReadOptionalGuid(el, "targetTaskId", index, errors, out var targetTaskId))
        {
            return null;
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

        TryReadOptionalGuid(el, "assigneeId", index, errors, out var assigneeId);
        var priority = ParsePriority(el, index, errors);
        var dueDate = ParseDueDate(el, index, errors);

        if (clearDueDate && dueDate is not null)
        {
            errors.Add($"actions[{index}]: 'dueDate' and 'clearDueDate' are mutually exclusive.");
        }

        if (clearAssignee && (assigneeId is not null || !string.IsNullOrWhiteSpace(assigneeName)))
        {
            errors.Add($"actions[{index}]: An assignee and 'clearAssignee' are mutually exclusive.");
        }

        var tags = ParseTags(el, index, errors);
        var subTaskTitles = ParseSubTaskTitles(el, index, errors);

        if (actionType == ProposedActionType.Create || title is not null)
        {
            title = TryValidateField(index, errors, () => DomainRules.NormalizeAndValidateTitle(title), title);
        }

        if (notes is not null)
        {
            notes = TryValidateField(index, errors, () =>
            {
                var normalized = DomainRules.NormalizeAndValidateNotes(notes);
                if (normalized.Length > DomainRules.MaxAgentNotesLength)
                {
                    errors.Add($"actions[{index}]: Notes cannot exceed {DomainRules.MaxAgentNotesLength} characters.");
                }

                return normalized;
            }, notes);
        }

        if (actionType == ProposedActionType.SplitSubtasks)
        {
            if (subTaskTitles is null || subTaskTitles.Count == 0)
            {
                errors.Add($"actions[{index}]: SplitSubtasks requires at least 1 subtask in 'subTaskTitles'.");
            }
            else if (subTaskTitles.Count > options.MaxSubTasksPerSplit)
            {
                errors.Add($"actions[{index}]: SplitSubtasks cannot add more than {options.MaxSubTasksPerSplit} subtasks at once.");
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

    public static string ExtractJsonObject(string raw)
    {
        var trimmed = raw.Trim();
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
        return firstBrace >= 0 && lastBrace > firstBrace
            ? trimmed[firstBrace..(lastBrace + 1)]
            : trimmed;
    }

    private static bool TryReadOptionalGuid(
        JsonElement el, string propertyName, int index, List<string> errors, out Guid? value)
    {
        value = null;
        if (!el.TryGetProperty(propertyName, out var prop) || prop.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (prop.ValueKind != JsonValueKind.String
            || !Guid.TryParse(prop.GetString(), out var parsed)
            || parsed == Guid.Empty)
        {
            errors.Add($"actions[{index}]: '{propertyName}' must be a valid non-empty GUID.");
            return false;
        }

        value = parsed;
        return true;
    }

    private static TodoPriority? ParsePriority(JsonElement el, int index, List<string> errors)
    {
        if (!el.TryGetProperty("priority", out var prop) || prop.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (prop.ValueKind == JsonValueKind.String
            && Enum.TryParse<TodoPriority>(prop.GetString(), ignoreCase: true, out var parsed))
        {
            return parsed;
        }

        errors.Add($"actions[{index}]: Invalid 'priority'. Allowed: Low, Medium, High, Urgent.");
        return null;
    }

    private static DateOnly? ParseDueDate(JsonElement el, int index, List<string> errors)
    {
        if (!el.TryGetProperty("dueDate", out var prop) || prop.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        var rawDue = prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;
        if (string.IsNullOrWhiteSpace(rawDue)
            || !DateOnly.TryParseExact(rawDue, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        {
            errors.Add($"actions[{index}]: Invalid 'dueDate' '{rawDue}'. Expected ISO format YYYY-MM-DD.");
            return null;
        }

        return TryValidateField<DateOnly?>(index, errors, () => DomainRules.ValidateDueDate(parsed), null);
    }

    private static IReadOnlyList<string>? ParseTags(JsonElement el, int index, List<string> errors)
    {
        if (!el.TryGetProperty("tags", out var prop) || prop.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (prop.ValueKind != JsonValueKind.Array)
        {
            errors.Add($"actions[{index}]: 'tags' must be an array of strings.");
            return null;
        }

        var rawTags = prop.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => item.GetString() ?? string.Empty)
            .ToList();
        return TryValidateField<IReadOnlyList<string>?>(index, errors, () => DomainRules.NormalizeAndValidateTags(rawTags), null);
    }

    private static IReadOnlyList<string>? ParseSubTaskTitles(JsonElement el, int index, List<string> errors)
    {
        if (!el.TryGetProperty("subTaskTitles", out var prop) || prop.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (prop.ValueKind != JsonValueKind.Array)
        {
            errors.Add($"actions[{index}]: 'subTaskTitles' must be an array of strings.");
            return null;
        }

        var list = new List<string>();
        foreach (var item in prop.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
            {
                errors.Add($"actions[{index}]: Every subtask title must be a string.");
                continue;
            }

            var normalized = TryValidateField<string?>(index, errors, () => DomainRules.NormalizeAndValidateSubTaskTitle(item.GetString()), null);
            if (normalized is not null)
            {
                list.Add(normalized);
            }
        }

        return list;
    }

    private static T TryValidateField<T>(int index, List<string> errors, Func<T> validate, T fallback)
    {
        try
        {
            return validate();
        }
        catch (DomainException ex)
        {
            errors.Add($"actions[{index}]: {ex.Message}");
            return fallback;
        }
    }

    private static string? ReadOptionalString(JsonElement el, string propertyName) =>
        el.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;
}
