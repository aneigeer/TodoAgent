namespace TodoAgent.Domain.Abstractions;

public sealed record PersistedAgentRun(
    Guid RunId,
    string Status,
    string PlanJson,
    string TraceJson,
    DateTimeOffset UpdatedAt);

/// <summary>
/// Persists AI action plans, execution traces, and lifecycle status history (pending / applied / dismissed / superseded)
/// across restarts so users can resume review and audit past runs.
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

    Task ClearPendingAgentRunsAsync(CancellationToken cancellationToken = default) =>
        MarkPendingAgentRunsAsync("dismissed", DateTimeOffset.UtcNow, cancellationToken);

    Task MarkPendingAgentRunsAsync(
        string finalStatus,
        DateTimeOffset now,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PersistedAgentRun>> ListRecentRunsAsync(
        int limit = 20,
        CancellationToken cancellationToken = default);
}
