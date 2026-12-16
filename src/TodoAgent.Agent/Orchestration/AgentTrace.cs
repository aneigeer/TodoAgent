using TodoAgent.Domain.Agent;

namespace TodoAgent.Agent.Orchestration;

public enum AgentTraceStepKind
{
    LlmCall = 0,
    ToolCall = 1,
    Validation = 2,
    Retry = 3,
    Error = 4,
}

public sealed record AgentTraceStep(
    int StepNumber,
    AgentTraceStepKind Kind,
    string Name,
    long DurationMs,
    string InputSummary,
    string OutputSummary,
    bool Succeeded);

public sealed record AgentTrace(
    string ModeName,
    string ModelName,
    long TotalDurationMs,
    int RetryCount,
    int EstimatedPromptTokens,
    int EstimatedCompletionTokens,
    bool TokensAreEstimated,
    IReadOnlyList<AgentTraceStep> Steps);

public sealed record AgentRunResult(
    bool Succeeded,
    AgentActionPlan? Plan,
    AgentTrace Trace,
    string? ErrorMessage = null,
    IReadOnlyList<string>? ValidationErrors = null)
{
    public static AgentRunResult Success(AgentActionPlan plan, AgentTrace trace) =>
        new(true, plan, trace, null, null);

    public static AgentRunResult Failure(
        string errorMessage,
        AgentTrace trace,
        IReadOnlyList<string>? validationErrors = null) =>
        new(false, null, trace, errorMessage, validationErrors);
}
