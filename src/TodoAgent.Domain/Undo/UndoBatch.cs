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
        IReadOnlyList<Guid> createdTaskIds,
        IReadOnlyDictionary<Guid, DateTimeOffset> expectedCurrentUpdatedAt)
    {
        BatchId = batchId;
        Description = description;
        CreatedAt = createdAt;
        PreviousStates = previousStates;
        CreatedTaskIds = createdTaskIds;
        ExpectedCurrentUpdatedAt = expectedCurrentUpdatedAt;
    }

    public Guid BatchId { get; }

    public string Description { get; }

    public DateTimeOffset CreatedAt { get; }

    public IReadOnlyList<TodoItem> PreviousStates { get; }

    public IReadOnlyList<Guid> CreatedTaskIds { get; }

    /// <summary>
    /// Optimistic concurrency guard: maps affected task IDs to their post-change UpdatedAt timestamps
    /// so Undo aborts if another actor (e.g., a subordinate via LAN sync) modified the task afterward.
    /// </summary>
    public IReadOnlyDictionary<Guid, DateTimeOffset> ExpectedCurrentUpdatedAt { get; }

    public bool IsEmpty => PreviousStates.Count == 0 && CreatedTaskIds.Count == 0;

    public static UndoBatch Create(
        string description,
        DateTimeOffset createdAt,
        IEnumerable<TodoItem>? previousStates = null,
        IEnumerable<Guid>? createdTaskIds = null,
        IReadOnlyDictionary<Guid, DateTimeOffset>? expectedCurrentUpdatedAt = null,
        Guid? batchId = null)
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

        var expectedMap = expectedCurrentUpdatedAt is null
            ? new Dictionary<Guid, DateTimeOffset>()
            : expectedCurrentUpdatedAt.ToDictionary(kv => kv.Key, kv => kv.Value.ToUniversalTime());

        return new UndoBatch(
            batchId is { } id && id != Guid.Empty ? id : Guid.NewGuid(),
            normalizedDescription,
            createdAt.ToUniversalTime(),
            clonedPrevious,
            distinctCreatedIds,
            expectedMap);
    }

    public static UndoBatch ForDeletedTask(TodoItem deletedItem, DateTimeOffset createdAt)
    {
        ArgumentNullException.ThrowIfNull(deletedItem);
        return Create($"Deleted \"{deletedItem.Title}\"", createdAt, previousStates: [deletedItem]);
    }
}
