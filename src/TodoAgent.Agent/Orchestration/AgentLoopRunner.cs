using System.Diagnostics;
using System.Text.Json;
using TodoAgent.Agent.Llm;
using TodoAgent.Agent.Tools;
using TodoAgent.Agent.Validation;
using TodoAgent.Domain.Agent;
using TodoAgent.Domain.Team;

namespace TodoAgent.Agent.Orchestration;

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

/// <summary>
/// Shared bounded LLM orchestration loop used by planning, meeting extraction, and team delegation.
/// Handles read-only Tool Calling, validator guardrail checks, structured repair retries, token estimation,
/// and unified error/trace capture including <see cref="JsonException"/>.
/// </summary>
internal static class AgentLoopRunner
{
    internal static async Task<AgentRunResult> RunAsync(
        AgentLoopRequest config,
        CancellationToken cancellationToken)
    {
        var totalSw = Stopwatch.StartNew();
        var steps = new List<AgentTraceStep>();
        var stepNumber = 1;
        var retryCount = 0;
        var promptTokens = 0;
        var completionTokens = 0;
        var tokensEstimated = true;
        var activeModel = config.Client.ModelName;

        AgentTrace BuildTrace() => new(
            ModeName: config.Client.ModeName,
            ModelName: activeModel,
            TotalDurationMs: totalSw.ElapsedMilliseconds,
            RetryCount: retryCount,
            EstimatedPromptTokens: promptTokens,
            EstimatedCompletionTokens: completionTokens,
            TokensAreEstimated: tokensEstimated,
            Steps: steps);

        try
        {
            var toolRounds = 0;
            IReadOnlyList<string> lastErrors = [];

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var allowTools = config.ReadTools is not null && toolRounds < config.Options.MaxToolRounds;
                var tools = allowTools ? config.ReadTools!.Definitions : [];
                var request = new LlmCompletionRequest(
                    Messages: config.Messages,
                    Tools: tools,
                    Temperature: config.Temperature,
                    ResponseFormatJsonObject: tools.Count == 0);

                var llmSw = Stopwatch.StartNew();
                var response = await config.Client.CompleteAsync(request, cancellationToken).ConfigureAwait(false);
                llmSw.Stop();

                activeModel = string.IsNullOrWhiteSpace(response.ModelName) ? activeModel : response.ModelName;
                if (response.Usage is not null)
                {
                    promptTokens += response.Usage.PromptTokens;
                    completionTokens += response.Usage.CompletionTokens;
                    tokensEstimated = tokensEstimated && response.Usage.IsEstimated;
                }
                else
                {
                    promptTokens += EstimateMessageTokens(config.Messages);
                    completionTokens += EstimateTextTokens(response.Content ?? string.Empty);
                }

                if (response.HasToolCalls && allowTools && config.ReadTools is not null)
                {
                    toolRounds++;
                    steps.Add(new AgentTraceStep(
                        stepNumber++,
                        AgentTraceStepKind.LlmCall,
                        $"{config.ToolRoundStepPrefix}{toolRounds})",
                        llmSw.ElapsedMilliseconds,
                        $"Messages={config.Messages.Count}",
                        $"Requested {response.ToolCalls.Count} tool call(s): {string.Join(", ", response.ToolCalls.Select(t => t.Name))}",
                        Succeeded: true));

                    config.Messages.Add(new LlmMessage(LlmRole.Assistant, response.Content, response.ToolCalls));

                    foreach (var toolCall in response.ToolCalls)
                    {
                        var toolSw = Stopwatch.StartNew();
                        var toolResult = await config.ReadTools.ExecuteAsync(toolCall, cancellationToken).ConfigureAwait(false);
                        toolSw.Stop();

                        steps.Add(new AgentTraceStep(
                            stepNumber++,
                            AgentTraceStepKind.ToolCall,
                            toolCall.Name,
                            toolSw.ElapsedMilliseconds,
                            Truncate(toolCall.ArgumentsJson, 120),
                            toolResult.OutputSummary,
                            Succeeded: toolResult.Succeeded));

                        config.Messages.Add(new LlmMessage(
                            Role: LlmRole.Tool,
                            Content: toolResult.JsonPayload,
                            ToolCallId: toolCall.Id,
                            ToolName: toolCall.Name));
                    }

                    continue;
                }

                var inputSummary = string.IsNullOrEmpty(config.PlanInputSummary)
                    ? $"Messages={config.Messages.Count}"
                    : config.PlanInputSummary;

                steps.Add(new AgentTraceStep(
                    stepNumber++,
                    AgentTraceStepKind.LlmCall,
                    retryCount == 0 ? config.PlanStepName : $"LLM Repair Attempt #{retryCount}",
                    llmSw.ElapsedMilliseconds,
                    inputSummary,
                    $"Received {(response.Content?.Length ?? 0)} chars",
                    Succeeded: !string.IsNullOrWhiteSpace(response.Content)));

                var valSw = Stopwatch.StartNew();
                var validation = await config.Validator
                    .ValidateAsync(response.Content, cancellationToken, delegatingLeader: config.DelegatingLeader)
                    .ConfigureAwait(false);
                valSw.Stop();

                var guardErrors = new List<string>(validation.Errors);
                if (validation.IsValid && validation.Plan is not null && config.ExtraPlanGuard is not null)
                {
                    var extraErrors = config.ExtraPlanGuard(validation.Plan);
                    if (extraErrors.Count > 0)
                    {
                        guardErrors.AddRange(extraErrors);
                    }
                }

                if (validation.IsValid && validation.Plan is not null && guardErrors.Count == 0)
                {
                    if (config.RejectEmptyActions && validation.Plan.Actions.Count == 0)
                    {
                        totalSw.Stop();
                        return AgentRunResult.Failure(
                            config.EmptyActionsMessage ?? "No actionable items were produced.",
                            BuildTrace());
                    }

                    steps.Add(new AgentTraceStep(
                        stepNumber++,
                        AgentTraceStepKind.Validation,
                        "ActionPlanValidator",
                        valSw.ElapsedMilliseconds,
                        config.ValidationInputSummary,
                        $"Passed ({validation.Plan.Actions.Count} {config.ValidationPassedNoun})",
                        Succeeded: true));

                    totalSw.Stop();
                    return AgentRunResult.Success(validation.Plan, BuildTrace());
                }

                lastErrors = guardErrors;
                steps.Add(new AgentTraceStep(
                    stepNumber++,
                    AgentTraceStepKind.Validation,
                    "ActionPlanValidator",
                    valSw.ElapsedMilliseconds,
                    config.ValidationInputSummary,
                    $"Blocked ({guardErrors.Count} error(s)): {Truncate(string.Join("; ", guardErrors), 180)}",
                    Succeeded: false));

                if (retryCount >= config.Options.MaxValidationRetries)
                {
                    totalSw.Stop();
                    var failureMessage = config.IncludeRetryCountInMaxFailure
                        ? $"{config.MaxRetriesFailurePrefix} after {retryCount} retries: {string.Join(" | ", lastErrors)}"
                        : $"{config.MaxRetriesFailurePrefix}{string.Join(" | ", lastErrors)}";
                    return AgentRunResult.Failure(failureMessage, BuildTrace(), lastErrors);
                }

                retryCount++;
                var repairPrompt = config.RepairPromptBuilder is not null
                    ? config.RepairPromptBuilder(guardErrors)
                    : BuildDefaultRepairPrompt(guardErrors);

                steps.Add(new AgentTraceStep(
                    stepNumber++,
                    AgentTraceStepKind.Retry,
                    $"Retry #{retryCount}",
                    DurationMs: 0,
                    $"Feeding {guardErrors.Count} validation error(s) back to LLM",
                    config.RetryOutputSummary,
                    Succeeded: true));

                config.Messages.Add(new LlmMessage(LlmRole.Assistant, response.Content ?? string.Empty));
                config.Messages.Add(new LlmMessage(LlmRole.User, repairPrompt));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            totalSw.Stop();
            steps.Add(new AgentTraceStep(
                stepNumber,
                AgentTraceStepKind.Error,
                "Cancelled",
                0,
                "User cancelled request",
                "Execution stopped before applying any changes",
                Succeeded: false));

            return AgentRunResult.Failure(config.CancelledMessage, BuildTrace());
        }
        catch (Exception ex) when (ex is JsonException or TimeoutException or HttpRequestException or InvalidOperationException)
        {
            totalSw.Stop();
            steps.Add(new AgentTraceStep(
                stepNumber,
                AgentTraceStepKind.Error,
                ex.GetType().Name,
                0,
                "LLM transport/runtime error",
                Truncate(ex.Message, 200),
                Succeeded: false));

            return AgentRunResult.Failure($"{config.FailureMessagePrefix}{ex.Message}", BuildTrace());
        }
    }

    private static string BuildDefaultRepairPrompt(IReadOnlyList<string> errors) =>
        "Your previous JSON ActionPlan failed strict validation:\n- "
        + string.Join("\n- ", errors)
        + "\nFix all issues and return ONLY a valid JSON object matching the ActionPlan schema.";

    private static int EstimateMessageTokens(List<LlmMessage> messages)
    {
        var chars = messages.Sum(m => m.Content?.Length ?? 0);
        return Math.Max(1, (int)Math.Ceiling(chars / 3.5));
    }

    private static int EstimateTextTokens(string text) =>
        Math.Max(1, (int)Math.Ceiling(text.Length / 3.5));

    private static string Truncate(string value, int maxLen) =>
        value.Length <= maxLen ? value : value[..maxLen] + "...";
}
