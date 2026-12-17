using System.Data.Common;
using System.Diagnostics;
using System.Text.Json;
using TodoAgent.Agent.Llm;
using TodoAgent.Agent.Observability;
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

/// <summary>
/// Production-hardened bounded LLM orchestration loop shared by planning, meeting extraction, and team delegation.
/// Enforces global wall-clock &amp; token budgets, per-round tool call caps, parallel read-only tool execution,
/// context window trimming, OpenTelemetry ActivitySource/Meter instrumentation, accurate token-estimation flags,
/// and unified error capture (including JsonException, KeyNotFoundException, and DbException).
/// </summary>
internal static class AgentLoopRunner
{
    private static readonly TimeSpan DefaultMaxTotalDuration = TimeSpan.FromSeconds(90);

    internal static async Task<AgentRunResult> RunAsync(
        AgentLoopRequest config,
        CancellationToken cancellationToken)
    {
        using var rootActivity = AgentTelemetry.ActivitySource.StartActivity("agent.run");
        rootActivity?.SetTag("agent.mode", config.Client.ModeName);
        rootActivity?.SetTag("agent.model", config.Client.ModelName);

        var totalSw = Stopwatch.StartNew();
        var steps = new List<AgentTraceStep>();
        var stepNumber = 1;
        var retryCount = 0;
        var promptTokens = 0;
        var completionTokens = 0;
        var anyTokensEstimated = false;
        var activeModel = config.Client.ModelName;

        var maxDuration = config.Options.MaxTotalDuration is { } d && d > TimeSpan.Zero
            ? d
            : DefaultMaxTotalDuration;
        var maxToolCallsPerRound = Math.Max(1, config.Options.MaxToolCallsPerRound);
        var maxTotalTokens = Math.Max(512, config.Options.MaxTotalTokens);
        var maxContextChars = Math.Max(2_000, config.Options.MaxContextChars);

        using var budgetCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budgetCts.CancelAfter(maxDuration);
        var runToken = budgetCts.Token;

        AgentTrace BuildTrace() => new(
            ModeName: config.Client.ModeName,
            ModelName: activeModel,
            TotalDurationMs: totalSw.ElapsedMilliseconds,
            RetryCount: retryCount,
            EstimatedPromptTokens: promptTokens,
            EstimatedCompletionTokens: completionTokens,
            TokensAreEstimated: anyTokensEstimated,
            Steps: steps);

        try
        {
            var toolRounds = 0;
            IReadOnlyList<string> lastErrors = [];

            while (true)
            {
                runToken.ThrowIfCancellationRequested();

                if (promptTokens + completionTokens > maxTotalTokens)
                {
                    totalSw.Stop();
                    steps.Add(new AgentTraceStep(
                        stepNumber,
                        AgentTraceStepKind.Error,
                        "TokenBudgetExceeded",
                        0,
                        $"Used={promptTokens + completionTokens}, Budget={maxTotalTokens}",
                        "Aborted run to enforce global token budget",
                        Succeeded: false));
                    return AgentRunResult.Failure(
                        $"Agent execution halted: token budget ({maxTotalTokens}) exceeded.",
                        BuildTrace());
                }

                var trimmedCount = TrimContextWindowIfNeeded(config.Messages, maxContextChars);
                if (trimmedCount > 0)
                {
                    steps.Add(new AgentTraceStep(
                        stepNumber++,
                        AgentTraceStepKind.Validation,
                        "ContextWindowTrim",
                        0,
                        $"Budget={maxContextChars} chars",
                        $"Trimmed {trimmedCount} older intermediate message(s)",
                        Succeeded: true));
                }

                var allowTools = config.ReadTools is not null && toolRounds < config.Options.MaxToolRounds;
                var tools = allowTools ? config.ReadTools!.Definitions : [];
                var request = new LlmCompletionRequest(
                    Messages: config.Messages,
                    Tools: tools,
                    Temperature: config.Temperature,
                    ResponseFormatJsonObject: tools.Count == 0,
                    OnStreamChunk: config.OnStreamChunk);

                using var llmActivity = AgentTelemetry.ActivitySource.StartActivity("agent.llm_call");
                var llmSw = Stopwatch.StartNew();
                var response = await config.Client.CompleteAsync(request, runToken).ConfigureAwait(false);
                llmSw.Stop();

                AgentTelemetry.LlmRequestsTotal.Add(1, new KeyValuePair<string, object?>("model", activeModel));

                activeModel = string.IsNullOrWhiteSpace(response.ModelName) ? activeModel : response.ModelName;
                if (response.Usage is not null)
                {
                    promptTokens += response.Usage.PromptTokens;
                    completionTokens += response.Usage.CompletionTokens;
                    anyTokensEstimated |= response.Usage.IsEstimated;
                    AgentTelemetry.LlmTokensTotal.Add(
                        response.Usage.PromptTokens + response.Usage.CompletionTokens,
                        new KeyValuePair<string, object?>("model", activeModel));
                }
                else
                {
                    var estPrompt = EstimateMessageTokens(config.Messages);
                    var estCompletion = EstimateTextTokens(response.Content ?? string.Empty);
                    promptTokens += estPrompt;
                    completionTokens += estCompletion;
                    anyTokensEstimated = true;
                    AgentTelemetry.LlmTokensTotal.Add(
                        estPrompt + estCompletion,
                        new KeyValuePair<string, object?>("model", activeModel));
                }

                llmActivity?.SetTag("llm.duration_ms", llmSw.ElapsedMilliseconds);
                llmActivity?.SetTag("llm.tool_calls", response.ToolCalls.Count);

                if (response.HasToolCalls && allowTools && config.ReadTools is not null)
                {
                    toolRounds++;
                    var acceptedCalls = response.ToolCalls.Take(maxToolCallsPerRound).ToList();
                    var droppedCalls = response.ToolCalls.Skip(maxToolCallsPerRound).ToList();

                    steps.Add(new AgentTraceStep(
                        stepNumber++,
                        AgentTraceStepKind.LlmCall,
                        $"{config.ToolRoundStepPrefix}{toolRounds})",
                        llmSw.ElapsedMilliseconds,
                        $"Messages={config.Messages.Count}",
                        droppedCalls.Count == 0
                            ? $"Requested {acceptedCalls.Count} tool call(s): {string.Join(", ", acceptedCalls.Select(t => t.Name))}"
                            : $"Requested {response.ToolCalls.Count} tool call(s), capped at {maxToolCallsPerRound}",
                        Succeeded: true));

                    config.Messages.Add(new LlmMessage(
                        LlmRole.Assistant,
                        response.Content,
                        response.ToolCalls,
                        ReasoningContent: response.ReasoningContent));

                    // Execute all accepted read-only tools concurrently via Task.WhenAll.
                    var toolTasks = acceptedCalls.Select(async toolCall =>
                    {
                        using var toolActivity = AgentTelemetry.ActivitySource.StartActivity($"agent.tool.{toolCall.Name}");
                        var toolSw = Stopwatch.StartNew();
                        var toolResult = await config.ReadTools.ExecuteAsync(toolCall, runToken).ConfigureAwait(false);
                        toolSw.Stop();
                        AgentTelemetry.ToolCallsTotal.Add(1, new KeyValuePair<string, object?>("tool", toolCall.Name));
                        return (toolCall, toolResult, toolSw.ElapsedMilliseconds);
                    }).ToArray();

                    var toolOutcomes = await Task.WhenAll(toolTasks).ConfigureAwait(false);
                    foreach (var (toolCall, toolResult, elapsedMs) in toolOutcomes)
                    {
                        steps.Add(new AgentTraceStep(
                            stepNumber++,
                            AgentTraceStepKind.ToolCall,
                            toolCall.Name,
                            elapsedMs,
                            Truncate(toolCall.ArgumentsJson, 120),
                            toolResult.OutputSummary,
                            Succeeded: toolResult.Succeeded));

                        config.Messages.Add(new LlmMessage(
                            Role: LlmRole.Tool,
                            Content: toolResult.JsonPayload,
                            ToolCallId: toolCall.Id,
                            ToolName: toolCall.Name));
                    }

                    foreach (var dropped in droppedCalls)
                    {
                        var errJson = JsonSerializer.Serialize(new
                        {
                            error = $"Exceeded per-round tool call limit ({maxToolCallsPerRound}).",
                        });
                        steps.Add(new AgentTraceStep(
                            stepNumber++,
                            AgentTraceStepKind.ToolCall,
                            dropped.Name,
                            0,
                            Truncate(dropped.ArgumentsJson, 120),
                            $"Skipped: per-round cap ({maxToolCallsPerRound}) exceeded",
                            Succeeded: false));
                        config.Messages.Add(new LlmMessage(
                            Role: LlmRole.Tool,
                            Content: errJson,
                            ToolCallId: dropped.Id,
                            ToolName: dropped.Name));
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
                    .ValidateAsync(response.Content, runToken, delegatingLeader: config.DelegatingLeader)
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
                    AgentTelemetry.AgentRunDurationMs.Record(totalSw.ElapsedMilliseconds);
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
                    AgentTelemetry.AgentRunDurationMs.Record(totalSw.ElapsedMilliseconds);
                    var failureMessage = config.IncludeRetryCountInMaxFailure
                        ? $"{config.MaxRetriesFailurePrefix} after {retryCount} retries: {string.Join(" | ", lastErrors)}"
                        : $"{config.MaxRetriesFailurePrefix}{string.Join(" | ", lastErrors)}";
                    return AgentRunResult.Failure(failureMessage, BuildTrace(), lastErrors);
                }

                retryCount++;
                AgentTelemetry.LlmRetriesTotal.Add(1, new KeyValuePair<string, object?>("model", activeModel));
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
        catch (OperationCanceledException) when (budgetCts.IsCancellationRequested)
        {
            totalSw.Stop();
            steps.Add(new AgentTraceStep(
                stepNumber,
                AgentTraceStepKind.Error,
                "TimeBudgetExceeded",
                0,
                $"Budget={maxDuration.TotalSeconds:F1}s",
                "Global wall-clock timeout reached",
                Succeeded: false));

            return AgentRunResult.Failure(
                $"{config.FailureMessagePrefix}global execution timeout ({maxDuration.TotalSeconds:F0}s) exceeded.",
                BuildTrace());
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or TimeoutException or HttpRequestException or InvalidOperationException or DbException)
        {
            totalSw.Stop();
            steps.Add(new AgentTraceStep(
                stepNumber,
                AgentTraceStepKind.Error,
                ex.GetType().Name,
                0,
                "LLM/DB runtime error",
                Truncate(ex.Message, 200),
                Succeeded: false));

            return AgentRunResult.Failure($"{config.FailureMessagePrefix}{ex.Message}", BuildTrace());
        }
    }

    internal static int TrimContextWindowIfNeeded(List<LlmMessage> messages, int maxContextChars)
    {
        var totalChars = messages.Sum(MeasureMessageChars);
        if (totalChars <= maxContextChars || messages.Count <= 3)
        {
            return 0;
        }

        // Partition messages[2..] into protocol-atomic groups so Assistant(tool_calls) and its paired
        // Tool(tool_call_id) responses are NEVER split apart (which causes HTTP 400 on OpenAI/DeepSeek/Qwen).
        var groups = BuildAtomicGroups(messages, startIndex: 2);
        if (groups.Count <= 1)
        {
            return 0;
        }

        var removed = 0;
        var groupIndex = 0;
        // Always keep messages[0] (System), messages[1] (initial User), and the most recent atomic group.
        while (totalChars > maxContextChars && groupIndex < groups.Count - 1)
        {
            var group = groups[groupIndex++];
            totalChars -= group.CharCount;
            removed += group.Length;
        }

        if (removed > 0)
        {
            messages.RemoveRange(2, removed);
        }

        return removed;
    }

    internal static int MeasureMessageChars(LlmMessage message)
    {
        var len = (message.Content?.Length ?? 0)
            + (message.ToolCallId?.Length ?? 0)
            + (message.ToolName?.Length ?? 0)
            + (message.ReasoningContent?.Length ?? 0);

        if (message.ToolCalls is { Count: > 0 })
        {
            foreach (var tc in message.ToolCalls)
            {
                len += (tc.Id?.Length ?? 0) + (tc.Name?.Length ?? 0) + (tc.ArgumentsJson?.Length ?? 0) + 16;
            }
        }

        return len;
    }

    private static List<(int StartIndex, int Length, int CharCount)> BuildAtomicGroups(
        List<LlmMessage> messages,
        int startIndex)
    {
        var groups = new List<(int StartIndex, int Length, int CharCount)>();
        var i = startIndex;
        while (i < messages.Count)
        {
            var current = messages[i];
            if (current.Role == LlmRole.Assistant && current.ToolCalls is { Count: > 0 })
            {
                var groupStart = i;
                var chars = MeasureMessageChars(current);
                i++;
                while (i < messages.Count && messages[i].Role == LlmRole.Tool)
                {
                    chars += MeasureMessageChars(messages[i]);
                    i++;
                }

                groups.Add((groupStart, i - groupStart, chars));
            }
            else if (current.Role == LlmRole.Assistant
                     && i + 1 < messages.Count
                     && messages[i + 1].Role == LlmRole.User)
            {
                var chars = MeasureMessageChars(current) + MeasureMessageChars(messages[i + 1]);
                groups.Add((i, 2, chars));
                i += 2;
            }
            else
            {
                groups.Add((i, 1, MeasureMessageChars(current)));
                i++;
            }
        }

        return groups;
    }

    private static string BuildDefaultRepairPrompt(IReadOnlyList<string> errors) =>
        "Your previous JSON ActionPlan failed strict validation:\n- "
        + string.Join("\n- ", errors)
        + "\nFix all issues and return ONLY a valid JSON object matching the ActionPlan schema.";

    private static int EstimateMessageTokens(List<LlmMessage> messages)
    {
        var chars = messages.Sum(MeasureMessageChars);
        return Math.Max(1, (int)Math.Ceiling(chars / 3.5));
    }

    private static int EstimateTextTokens(string text) =>
        Math.Max(1, (int)Math.Ceiling(text.Length / 3.5));

    private static string Truncate(string value, int maxLen) =>
        value.Length <= maxLen ? value : value[..maxLen] + "...";
}
