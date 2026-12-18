using System.Diagnostics;
using TodoAgent.Agent.Llm;
using TodoAgent.Agent.Tools;
using TodoAgent.Agent.Validation;
using TodoAgent.Domain.Agent;
using TodoAgent.Domain.Team;

namespace TodoAgent.Agent.Orchestration;

internal enum AgentLoopState
{
    PrepareTurn = 0,
    InvokeLlm = 1,
    ExecuteTools = 2,
    ValidatePlan = 3,
    ScheduleRepair = 4,
    Completed = 5,
    Failed = 6,
}

internal sealed record AgentLoopRequest(
    ILlmClient Client,
    ActionPlanValidator Validator,
    TaskPlanningAgentOptions Options,
    List<LlmMessage> Messages,
    double Temperature = 0.2,
    TodoReadTools? ReadTools = null,
    TeamMember? DelegatingLeader = null,
    Func<AgentActionPlan, IReadOnlyList<string>>? ExtraPlanGuard = null,
    bool RejectEmptyActions = false,
    string? EmptyActionsMessage = null,
    IProgress<string>? OnStreamChunk = null,
    string ToolRoundStepPrefix = "LLM Round (Tool Request #",
    string PlanStepName = "LLM Plan Generation",
    string PlanInputSummary = "",
    string ValidationInputSummary = "Guardrail schema & DB existence check",
    string ValidationPassedNoun = "validated action(s)",
    string RetryOutputSummary = "Requesting repaired JSON ActionPlan",
    string CancelledMessage = "Planning was cancelled.",
    string FailureMessagePrefix = "Agent execution failed: ",
    string MaxRetriesFailurePrefix = "ActionPlan failed safety validation",
    bool IncludeRetryCountInMaxFailure = true,
    Func<IReadOnlyList<string>, string>? RepairPromptBuilder = null);

internal sealed class AgentLoopContext
{
    public AgentLoopContext(AgentLoopRequest config, CancellationToken runToken)
    {
        Config = config;
        RunToken = runToken;
        ActiveModel = config.Client.ModelName;
        MaxToolCallsPerRound = Math.Max(1, config.Options.MaxToolCallsPerRound);
        MaxTotalTokens = Math.Max(512, config.Options.MaxTotalTokens);
        MaxContextChars = Math.Max(2_000, config.Options.MaxContextChars);
    }

    public AgentLoopRequest Config { get; }
    public CancellationToken RunToken { get; }
    public int MaxToolCallsPerRound { get; }
    public int MaxTotalTokens { get; }
    public int RemainingOutputTokens { get; set; }
    public int MaxContextChars { get; }
    public Stopwatch TotalSw { get; } = Stopwatch.StartNew();
    public List<AgentTraceStep> Steps { get; } = [];
    public AgentLoopState State { get; set; } = AgentLoopState.PrepareTurn;
    public int StepNumber { get; set; } = 1;
    public int ToolRounds { get; set; }
    public int RetryCount { get; set; }
    public int TransitionCount { get; set; }
    public int PromptTokens { get; set; }
    public int CompletionTokens { get; set; }
    public bool AnyTokensEstimated { get; set; }
    public string ActiveModel { get; set; }
    public LlmCompletionResponse? LastResponse { get; set; }
    public long LastLlmElapsedMs { get; set; }
    public AgentActionPlan? ValidatedPlan { get; set; }
    public string? FailureMessage { get; set; }
    public IReadOnlyList<string> LastErrors { get; set; } = [];

    public IReadOnlyList<LlmToolDefinition> GetAvailableTools() =>
        Config.ReadTools is { } readTools && ToolRounds < Config.Options.MaxToolRounds
            ? readTools.Definitions
            : [];

    public void AddStep(AgentTraceStepKind kind, string name, long durationMs, string input, string output, bool succeeded) =>
        Steps.Add(new AgentTraceStep(StepNumber++, kind, name, durationMs, input, output, succeeded));

    public AgentTrace BuildTrace() => new(
        ModeName: Config.Client.ModeName,
        ModelName: ActiveModel,
        TotalDurationMs: TotalSw.ElapsedMilliseconds,
        RetryCount: RetryCount,
        EstimatedPromptTokens: PromptTokens,
        EstimatedCompletionTokens: CompletionTokens,
        TokensAreEstimated: AnyTokensEstimated,
        Steps: Steps);
}
