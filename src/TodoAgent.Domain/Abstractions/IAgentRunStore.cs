namespace TodoAgent.Domain.Abstractions;

/// <summary>
/// Persists pending AI action plans and execution traces across restarts so users can resume review.
/// </summary>
public interface IAgentRunStore
{
    Task SavePendingAgentRunAsync(
        Guid runId,
        string planJson,
        string traceJson,
        DateTimeOffset now,
        CancellationToken cancellationToken = default);

    Task<(Guid RunId, string PlanJson, string TraceJson)?> LoadLatestPendingAgentRunAsync(
        CancellationToken cancellationToken = default);

    Task ClearPendingAgentRunsAsync(CancellationToken cancellationToken = default);
}
