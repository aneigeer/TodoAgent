using TodoAgent.Domain.Models;

namespace TodoAgent.Domain.Undo;

/// <summary>
/// Atomic reversible snapshot capturing pre-change states and newly created task IDs.
/// </summary>
public sealed class UndoBatch
{
    private UndoBatch(
        Guid batchId,
        string description,
        DateTimeOffset createdAt,
        IReadOnlyList<TodoItem> previousStates,
        IReadOnlyList<Guid> createdTaskIds)
    {
        BatchId = batchId;
        Description = description;
        CreatedAt = createdAt;
        PreviousStates = previousStates;
        CreatedTaskIds = createdTaskIds;
    }

    public Guid BatchId { get; }

    public string Description { get; }

    public DateTimeOffset CreatedAt { get; }

    public IReadOnlyList<TodoItem> PreviousStates { get; }

    public IReadOnlyList<Guid> CreatedTaskIds { get; }

    public bool IsEmpty => PreviousStates.Count == 0 && CreatedTaskIds.Count == 0;

    public static UndoBatch Create(
        string description,
        DateTimeOffset createdAt,
        IEnumerable<TodoItem>? previousStates = null,
        IEnumerable<Guid>? createdTaskIds = null)
    {
        var normalizedDescription = string.IsNullOrWhiteSpace(description)
            ? "Undo last action"
            : description.Trim();

        var clonedPrevious = previousStates is null
            ? []
            : previousStates.Select(item => item.Clone()).ToList();

        var distinctCreatedIds = createdTaskIds is null
            ? []
            : createdTaskIds.Where(id => id != Guid.Empty).Distinct().ToList();

        return new UndoBatch(
            Guid.NewGuid(),
            normalizedDescription,
            createdAt.ToUniversalTime(),
            clonedPrevious,
            distinctCreatedIds);
    }

    public static UndoBatch ForDeletedTask(TodoItem deletedItem, DateTimeOffset createdAt)
    {
        ArgumentNullException.ThrowIfNull(deletedItem);
        return Create($"Deleted \"{deletedItem.Title}\"", createdAt, previousStates: [deletedItem]);
    }
}
