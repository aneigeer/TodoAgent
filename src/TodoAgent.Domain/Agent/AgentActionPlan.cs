namespace TodoAgent.Domain.Agent;

/// <summary>
/// Validated batch of proposed task mutations produced by the planning agent.
/// </summary>
public sealed record AgentActionPlan(
    Guid PlanId,
    string Summary,
    IReadOnlyList<ProposedAction> Actions,
    DateTimeOffset CreatedAt)
{
    public bool IsEmpty => Actions.Count == 0;
}
