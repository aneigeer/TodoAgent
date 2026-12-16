using TodoAgent.Domain.Undo;

namespace TodoAgent.Domain.Agent;

/// <summary>
/// Outcome of applying a reviewed <see cref="AgentActionPlan"/> inside a single database transaction.
/// </summary>
public sealed record ApplyPlanResult(
    Guid PlanId,
    int AppliedCount,
    IReadOnlyList<Guid> AffectedTaskIds,
    UndoBatch UndoBatch);
