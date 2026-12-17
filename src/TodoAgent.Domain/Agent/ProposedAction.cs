using TodoAgent.Domain.Models;

namespace TodoAgent.Domain.Agent;

/// <summary>
/// Strongly-typed single change proposed by the planning agent for human review before persistence.
/// </summary>
public sealed record ProposedAction
{
    public Guid ActionId { get; init; } = Guid.NewGuid();

    public required ProposedActionType Type { get; init; }

    public Guid? TargetTaskId { get; init; }

    public string? TargetTaskTitleSnapshot { get; init; }

    public DateTimeOffset? ExpectedUpdatedAt { get; init; }

    public string? Title { get; init; }

    public string? Notes { get; init; }

    public TodoPriority? Priority { get; init; }

    public DateOnly? DueDate { get; init; }

    public bool ClearDueDate { get; init; }

    public IReadOnlyList<string>? Tags { get; init; }

    public IReadOnlyList<string>? SubTaskTitles { get; init; }

    public Guid? AssigneeId { get; init; }

    public string? AssigneeNameSnapshot { get; init; }

    public bool ClearAssignee { get; init; }

    public Guid? AssignedById { get; init; }

    public string? AssignedByNameSnapshot { get; init; }

    public string Rationale { get; init; } = string.Empty;

    public bool RequiresTargetTask => Type != ProposedActionType.Create;

    public bool HasUpdatePayload =>
        Title is not null
        || Notes is not null
        || Priority is not null
        || DueDate is not null
        || ClearDueDate
        || Tags is not null
        || AssigneeId is not null
        || ClearAssignee;
}
