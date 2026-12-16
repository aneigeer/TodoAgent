using TodoAgent.Domain.Validation;

namespace TodoAgent.Domain.Models;

/// <summary>
/// Represents an actionable child checklist item owned by a <see cref="TodoItem"/>.
/// </summary>
public sealed class SubTaskItem
{
    private SubTaskItem(Guid id, string title, bool isCompleted, int sortOrder)
    {
        Id = id;
        Title = title;
        IsCompleted = isCompleted;
        SortOrder = sortOrder;
    }

    public Guid Id { get; }

    public string Title { get; private set; }

    public bool IsCompleted { get; private set; }

    public int SortOrder { get; private set; }

    public static SubTaskItem Create(string title, int sortOrder = 0)
    {
        if (sortOrder < 0)
        {
            throw new DomainException("INVALID_SORT_ORDER", "Subtask sort order cannot be negative.");
        }

        var normalizedTitle = DomainRules.NormalizeAndValidateSubTaskTitle(title);
        return new SubTaskItem(Guid.NewGuid(), normalizedTitle, isCompleted: false, sortOrder);
    }

    public static SubTaskItem Rehydrate(Guid id, string title, bool isCompleted, int sortOrder)
    {
        if (id == Guid.Empty)
        {
            throw new DomainException("INVALID_SUBTASK_ID", "Subtask id cannot be empty.");
        }

        if (sortOrder < 0)
        {
            throw new DomainException("INVALID_SORT_ORDER", "Subtask sort order cannot be negative.");
        }

        var normalizedTitle = DomainRules.NormalizeAndValidateSubTaskTitle(title);
        return new SubTaskItem(id, normalizedTitle, isCompleted, sortOrder);
    }

    public void Rename(string title)
    {
        Title = DomainRules.NormalizeAndValidateSubTaskTitle(title);
    }

    public void SetCompleted(bool isCompleted)
    {
        IsCompleted = isCompleted;
    }

    public void SetSortOrder(int sortOrder)
    {
        if (sortOrder < 0)
        {
            throw new DomainException("INVALID_SORT_ORDER", "Subtask sort order cannot be negative.");
        }

        SortOrder = sortOrder;
    }

    public SubTaskItem Clone() => new(Id, Title, IsCompleted, SortOrder);
}
