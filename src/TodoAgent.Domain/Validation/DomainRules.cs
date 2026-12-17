namespace TodoAgent.Domain.Validation;

/// <summary>
/// Central validation constants and pure helper rules for Todo domain objects.
/// </summary>
public static class DomainRules
{
    public const int MaxTitleLength = 200;
    public const int MaxNotesLength = 200_000;
    public const int MaxAgentNotesLength = 4_000;
    public const int MaxSubTaskTitleLength = 160;
    public const int MaxSubTaskCount = 50;
    public const int MaxTagLength = 32;
    public const int MaxTagCount = 10;
    public const int MinAllowedYear = 2000;
    public const int MaxAllowedYear = 2100;
    public const int DefaultQueryLimit = 200;
    public const int MaxQueryLimit = 1000;

    public static string NormalizeAndValidateTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            throw new DomainException("TITLE_REQUIRED", "Task title cannot be empty.");
        }

        var normalized = title.Trim();
        if (normalized.Length > MaxTitleLength)
        {
            throw new DomainException(
                "TITLE_TOO_LONG",
                $"Task title cannot exceed {MaxTitleLength} characters.");
        }

        return normalized;
    }

    public static string NormalizeAndValidateNotes(string? notes)
    {
        if (string.IsNullOrEmpty(notes))
        {
            return string.Empty;
        }

        var normalized = notes.Trim();
        if (normalized.Length > MaxNotesLength)
        {
            throw new DomainException(
                "NOTES_TOO_LONG",
                $"正文超过 {MaxNotesLength} 字，请分段保存。");
        }

        return normalized;
    }

    public static string NormalizeAndValidateSubTaskTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            throw new DomainException("SUBTASK_TITLE_REQUIRED", "Subtask title cannot be empty.");
        }

        var normalized = title.Trim();
        if (normalized.Length > MaxSubTaskTitleLength)
        {
            throw new DomainException(
                "SUBTASK_TITLE_TOO_LONG",
                $"Subtask title cannot exceed {MaxSubTaskTitleLength} characters.");
        }

        return normalized;
    }

    public static DateOnly? ValidateDueDate(DateOnly? dueDate)
    {
        if (dueDate is null)
        {
            return null;
        }

        if (dueDate.Value.Year < MinAllowedYear || dueDate.Value.Year > MaxAllowedYear)
        {
            throw new DomainException(
                "DUE_DATE_OUT_OF_RANGE",
                $"Due date year must be between {MinAllowedYear} and {MaxAllowedYear}.");
        }

        return dueDate;
    }

    public static IReadOnlyList<string> NormalizeAndValidateTags(IEnumerable<string>? tags)
    {
        if (tags is null)
        {
            return [];
        }

        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawTag in tags)
        {
            if (string.IsNullOrWhiteSpace(rawTag))
            {
                continue;
            }

            var normalized = rawTag.Trim().TrimStart('#');
            if (normalized.Length == 0)
            {
                continue;
            }

            if (normalized.Length > MaxTagLength)
            {
                throw new DomainException(
                    "TAG_TOO_LONG",
                    $"Tag '{normalized}' exceeds {MaxTagLength} characters.");
            }

            if (seen.Add(normalized))
            {
                result.Add(normalized);
            }
        }

        if (result.Count > MaxTagCount)
        {
            throw new DomainException(
                "TOO_MANY_TAGS",
                $"A task cannot have more than {MaxTagCount} tags.");
        }

        return result;
    }

    public static int ValidateQueryLimit(int limit)
    {
        if (limit < 1 || limit > MaxQueryLimit)
        {
            throw new DomainException(
                "INVALID_QUERY_LIMIT",
                $"Query limit must be between 1 and {MaxQueryLimit}.");
        }

        return limit;
    }

    public static DateOnly GetLocalToday(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        return DateOnly.FromDateTime(timeProvider.GetLocalNow().DateTime);
    }
}
