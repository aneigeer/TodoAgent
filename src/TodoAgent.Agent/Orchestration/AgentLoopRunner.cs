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

/// <summary>
/// Explicit finite-state-machine LLM orchestration runtime shared by planning, meeting extraction, and delegation:
/// <c>PrepareTurn -&gt; InvokeLlm -&gt; (ExecuteTools -&gt; PrepareTurn)* -&gt; ValidatePlan -&gt; (ScheduleRepair -&gt; PrepareTurn)* -&gt; Completed | Failed</c>.
/// Enforces pre-flight CJK/JSON-aware token budgets, protocol-atomic context trimming with single-payload truncation,
/// Structured Outputs JSON Schema with automatic fallback, parallel read-only tool calls, and OpenTelemetry
/// <c>gen_ai.*</c> spans &amp; metrics.
/// </summary>
internal static class AgentLoopRunner
{
    private static readonly TimeSpan DefaultMaxTotalDuration = TimeSpan.FromSeconds(90);

    internal static async Task<AgentRunResult> RunAsync(
        AgentLoopRequest config,
        CancellationToken cancellationToken)
    {
        using var rootActivity = AgentTelemetry.ActivitySource.StartActivity("gen_ai.agent.run");
        rootActivity?.SetTag("gen_ai.system", config.Client.ModeName);
        rootActivity?.SetTag("gen_ai.request.model", config.Client.ModelName);
        rootActivity?.SetTag("todoagent.prompt_version", PromptRegistry.CurrentPromptVersion);

        var maxDuration = config.Options.MaxTotalDuration is { } d && d > TimeSpan.Zero
            ? d
            : DefaultMaxTotalDuration;

        using var budgetCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budgetCts.CancelAfter(maxDuration);

        var ctx = new LoopContext(config, budgetCts.Token, maxDuration);

        try
        {
            while (ctx.State is not (AgentLoopState.Completed or AgentLoopState.Failed))
            {
                ctx.RunToken.ThrowIfCancellationRequested();
                ctx.State = ctx.State switch
                {
                    AgentLoopState.PrepareTurn => ExecutePrepareTurn(ctx),
                    AgentLoopState.InvokeLlm => await ExecuteInvokeLlmAsync(ctx).ConfigureAwait(false),
                    AgentLoopState.ExecuteTools => await ExecuteToolsAsync(ctx).ConfigureAwait(false),
                    AgentLoopState.ValidatePlan => await ExecuteValidatePlanAsync(ctx).ConfigureAwait(false),
                    AgentLoopState.ScheduleRepair => ExecuteScheduleRepair(ctx),
                    _ => AgentLoopState.Failed,
                };
            }

            ctx.TotalSw.Stop();
            rootActivity?.SetTag("gen_ai.usage.input_tokens", ctx.PromptTokens);
            rootActivity?.SetTag("gen_ai.usage.output_tokens", ctx.CompletionTokens);
            rootActivity?.SetTag("todoagent.state_transitions", ctx.TransitionCount);
            AgentTelemetry.AgentRunDurationMs.Record(ctx.TotalSw.ElapsedMilliseconds);

            if (ctx.State == AgentLoopState.Completed && ctx.ValidatedPlan is not null)
            {
                return AgentRunResult.Success(ctx.ValidatedPlan, ctx.BuildTrace());
            }

            rootActivity?.SetStatus(ActivityStatusCode.Error, ctx.FailureMessage ?? "Agent run failed");
            return AgentRunResult.Failure(
                ctx.FailureMessage ?? "Agent execution failed.",
                ctx.BuildTrace(),
                ctx.LastErrors);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            ctx.TotalSw.Stop();
            rootActivity?.SetStatus(ActivityStatusCode.Error, "Cancelled");
            ctx.Steps.Add(new AgentTraceStep(
                ctx.StepNumber,
                AgentTraceStepKind.Error,
                "Cancelled",
                0,
                "User cancelled request",
                "Execution stopped before applying any changes",
                Succeeded: false));

            return AgentRunResult.Failure(config.CancelledMessage, ctx.BuildTrace());
        }
        catch (OperationCanceledException) when (budgetCts.IsCancellationRequested)
        {
            ctx.TotalSw.Stop();
            rootActivity?.SetStatus(ActivityStatusCode.Error, "TimeBudgetExceeded");
            ctx.Steps.Add(new AgentTraceStep(
                ctx.StepNumber,
                AgentTraceStepKind.Error,
                "TimeBudgetExceeded",
                0,
                $"Budget={maxDuration.TotalSeconds:F1}s",
                "Global wall-clock timeout reached",
                Succeeded: false));

            return AgentRunResult.Failure(
                $"{config.FailureMessagePrefix}global execution timeout ({maxDuration.TotalSeconds:F0}s) exceeded.",
                ctx.BuildTrace());
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or TimeoutException or HttpRequestException or InvalidOperationException or DbException or IOException)
        {
            ctx.TotalSw.Stop();
            rootActivity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            ctx.Steps.Add(new AgentTraceStep(
                ctx.StepNumber,
                AgentTraceStepKind.Error,
                ex.GetType().Name,
                0,
                "LLM/DB runtime error",
                Truncate(ex.Message, 200),
                Succeeded: false));

            return AgentRunResult.Failure($"{config.FailureMessagePrefix}{ex.Message}", ctx.BuildTrace());
        }
    }

    private static AgentLoopState ExecutePrepareTurn(LoopContext ctx)
    {
        ctx.TransitionCount++;

        var trimmedCount = TrimContextWindowIfNeeded(ctx.Config.Messages, ctx.MaxContextChars);
        if (trimmedCount > 0)
        {
            ctx.Steps.Add(new AgentTraceStep(
                ctx.StepNumber++,
                AgentTraceStepKind.Validation,
                "ContextWindowTrim",
                0,
                $"Budget={ctx.MaxContextChars} chars",
                $"Trimmed/truncated {trimmedCount} context message(s)",
                Succeeded: true));
        }

        if (ctx.Config.Messages.Sum(MeasureMessageChars) > ctx.MaxContextChars)
        {
            ctx.FailureMessage = "Agent context is too large to fit without dropping required conversation state.";
            ctx.Steps.Add(new AgentTraceStep(ctx.StepNumber++, AgentTraceStepKind.Error, "ContextWindowExceeded",
                0, $"Limit={ctx.MaxContextChars} chars", ctx.FailureMessage, Succeeded: false));
            return AgentLoopState.Failed;
        }

        // Pre-flight token budget check: estimate upcoming prompt BEFORE incurring an over-budget API call.
        var tools = GetAvailableTools(ctx);
        var estimatedNextPrompt = EstimatePrompt(ctx.Config.Messages, tools);
        ctx.RemainingOutputTokens = ctx.MaxTotalTokens - ctx.PromptTokens - ctx.CompletionTokens - estimatedNextPrompt;
        if (ctx.RemainingOutputTokens <= 0)
        {
            ctx.Steps.Add(new AgentTraceStep(
                ctx.StepNumber,
                AgentTraceStepKind.Error,
                "TokenBudgetExceeded",
                0,
                $"Used={ctx.PromptTokens + ctx.CompletionTokens}, NextEst={estimatedNextPrompt}, Budget={ctx.MaxTotalTokens}",
                "Aborted pre-flight to enforce global token budget",
                Succeeded: false));
            ctx.FailureMessage = $"Agent execution halted: token budget ({ctx.MaxTotalTokens}) exceeded.";
            return AgentLoopState.Failed;
        }

        return AgentLoopState.InvokeLlm;
    }

    private static async Task<AgentLoopState> ExecuteInvokeLlmAsync(LoopContext ctx)
    {
        ctx.TransitionCount++;

        var tools = GetAvailableTools(ctx);
        var allowTools = tools.Count > 0;
        var request = new LlmCompletionRequest(
            Messages: ctx.Config.Messages,
            Tools: tools,
            Temperature: ctx.Config.Temperature,
            ResponseFormatJsonObject: tools.Count == 0,
            OnStreamChunk: ctx.Config.OnStreamChunk,
            ResponseJsonSchema: tools.Count == 0 ? PromptRegistry.ActionPlanJsonSchema : null,
            ResponseSchemaName: tools.Count == 0 ? PromptRegistry.ActionPlanSchemaName : null,
            MaxOutputTokens: ctx.RemainingOutputTokens);

        using var llmActivity = AgentTelemetry.ActivitySource.StartActivity("gen_ai.chat.completion");
        llmActivity?.SetTag("gen_ai.system", ctx.Config.Client.ModeName);
        llmActivity?.SetTag("gen_ai.request.model", ctx.ActiveModel);
        llmActivity?.SetTag("gen_ai.request.temperature", ctx.Config.Temperature);

        var llmSw = Stopwatch.StartNew();
        var response = await ctx.Config.Client.CompleteAsync(request, ctx.RunToken).ConfigureAwait(false);
        llmSw.Stop();

        AgentTelemetry.LlmRequestsTotal.Add(1, new KeyValuePair<string, object?>("gen_ai.request.model", ctx.ActiveModel));

        ctx.ActiveModel = string.IsNullOrWhiteSpace(response.ModelName) ? ctx.ActiveModel : response.ModelName;
        if (response.Usage is not null)
        {
            ctx.PromptTokens += response.Usage.PromptTokens;
            ctx.CompletionTokens += response.Usage.CompletionTokens;
            ctx.AnyTokensEstimated |= response.Usage.IsEstimated;
            llmActivity?.SetTag("gen_ai.usage.input_tokens", response.Usage.PromptTokens);
            llmActivity?.SetTag("gen_ai.usage.output_tokens", response.Usage.CompletionTokens);
            AgentTelemetry.LlmTokensTotal.Add(
                response.Usage.PromptTokens + response.Usage.CompletionTokens,
                new KeyValuePair<string, object?>("gen_ai.request.model", ctx.ActiveModel));
        }
        else
        {
            var estPrompt = EstimatePrompt(ctx.Config.Messages, tools);
            var estCompletion = TokenEstimator.EstimateText(response.Content)
                + TokenEstimator.EstimateText(response.ReasoningContent)
                + response.ToolCalls.Sum(call => TokenEstimator.EstimateText(call.Name) + TokenEstimator.EstimateText(call.ArgumentsJson));
            ctx.PromptTokens += estPrompt;
            ctx.CompletionTokens += estCompletion;
            ctx.AnyTokensEstimated = true;
            llmActivity?.SetTag("gen_ai.usage.input_tokens", estPrompt);
            llmActivity?.SetTag("gen_ai.usage.output_tokens", estCompletion);
            AgentTelemetry.LlmTokensTotal.Add(
                estPrompt + estCompletion,
                new KeyValuePair<string, object?>("gen_ai.request.model", ctx.ActiveModel));
        }

        llmActivity?.SetTag("gen_ai.response.finish_reasons", response.FinishReason ?? "stop");
        llmActivity?.SetTag("llm.duration_ms", llmSw.ElapsedMilliseconds);
        llmActivity?.SetTag("llm.tool_calls", response.ToolCalls.Count);

        ctx.LastResponse = response;
        ctx.LastLlmElapsedMs = llmSw.ElapsedMilliseconds;
        ctx.LastAllowTools = allowTools;

        return response.HasToolCalls && allowTools && ctx.Config.ReadTools is not null
            ? AgentLoopState.ExecuteTools
            : AgentLoopState.ValidatePlan;
    }

    private static async Task<AgentLoopState> ExecuteToolsAsync(LoopContext ctx)
    {
        ctx.TransitionCount++;
        var response = ctx.LastResponse!;
        var readTools = ctx.Config.ReadTools!;

        ctx.ToolRounds++;
        var acceptedCalls = response.ToolCalls.Take(ctx.MaxToolCallsPerRound).ToList();
        var droppedCalls = response.ToolCalls.Skip(ctx.MaxToolCallsPerRound).ToList();

        ctx.Steps.Add(new AgentTraceStep(
            ctx.StepNumber++,
            AgentTraceStepKind.LlmCall,
            $"{ctx.Config.ToolRoundStepPrefix}{ctx.ToolRounds})",
            ctx.LastLlmElapsedMs,
            $"Messages={ctx.Config.Messages.Count}",
            droppedCalls.Count == 0
                ? $"Requested {acceptedCalls.Count} tool call(s): {string.Join(", ", acceptedCalls.Select(t => t.Name))}"
                : $"Requested {response.ToolCalls.Count} tool call(s), capped at {ctx.MaxToolCallsPerRound}",
            Succeeded: true));

        ctx.Config.Messages.Add(new LlmMessage(
            LlmRole.Assistant,
            response.Content,
            response.ToolCalls,
            ReasoningContent: response.ReasoningContent));

        var toolTasks = acceptedCalls.Select(async toolCall =>
        {
            using var toolActivity = AgentTelemetry.ActivitySource.StartActivity($"gen_ai.tool.{toolCall.Name}");
            toolActivity?.SetTag("gen_ai.tool.name", toolCall.Name);
            var toolSw = Stopwatch.StartNew();
            var toolResult = await readTools.ExecuteAsync(toolCall, ctx.RunToken).ConfigureAwait(false);
            toolSw.Stop();
            if (!toolResult.Succeeded)
            {
                toolActivity?.SetStatus(ActivityStatusCode.Error, toolResult.OutputSummary);
            }

            AgentTelemetry.ToolCallsTotal.Add(1, new KeyValuePair<string, object?>("gen_ai.tool.name", toolCall.Name));
            return (toolCall, toolResult, toolSw.ElapsedMilliseconds);
        }).ToArray();

        var toolOutcomes = await Task.WhenAll(toolTasks).ConfigureAwait(false);
        foreach (var (toolCall, toolResult, elapsedMs) in toolOutcomes)
        {
            ctx.Steps.Add(new AgentTraceStep(
                ctx.StepNumber++,
                AgentTraceStepKind.ToolCall,
                toolCall.Name,
                elapsedMs,
                Truncate(toolCall.ArgumentsJson, 120),
                toolResult.OutputSummary,
                Succeeded: toolResult.Succeeded));

            ctx.Config.Messages.Add(new LlmMessage(
                Role: LlmRole.Tool,
                Content: toolResult.JsonPayload,
                ToolCallId: toolCall.Id,
                ToolName: toolCall.Name));
        }

        foreach (var dropped in droppedCalls)
        {
            var errJson = JsonSerializer.Serialize(new
            {
                error = $"Exceeded per-round tool call limit ({ctx.MaxToolCallsPerRound}).",
            });
            ctx.Steps.Add(new AgentTraceStep(
                ctx.StepNumber++,
                AgentTraceStepKind.ToolCall,
                dropped.Name,
                0,
                Truncate(dropped.ArgumentsJson, 120),
                $"Skipped: per-round cap ({ctx.MaxToolCallsPerRound}) exceeded",
                Succeeded: false));
            ctx.Config.Messages.Add(new LlmMessage(
                Role: LlmRole.Tool,
                Content: errJson,
                ToolCallId: dropped.Id,
                ToolName: dropped.Name));
        }

        return AgentLoopState.PrepareTurn;
    }

    private static async Task<AgentLoopState> ExecuteValidatePlanAsync(LoopContext ctx)
    {
        ctx.TransitionCount++;
        var response = ctx.LastResponse!;

        var inputSummary = string.IsNullOrEmpty(ctx.Config.PlanInputSummary)
            ? $"Messages={ctx.Config.Messages.Count}"
            : ctx.Config.PlanInputSummary;

        ctx.Steps.Add(new AgentTraceStep(
            ctx.StepNumber++,
            AgentTraceStepKind.LlmCall,
            ctx.RetryCount == 0 ? ctx.Config.PlanStepName : $"LLM Repair Attempt #{ctx.RetryCount}",
            ctx.LastLlmElapsedMs,
            inputSummary,
            $"Received {(response.Content?.Length ?? 0)} chars",
            Succeeded: !string.IsNullOrWhiteSpace(response.Content)));

        var valSw = Stopwatch.StartNew();
        var validation = await ctx.Config.Validator
            .ValidateAsync(response.Content, ctx.RunToken, delegatingLeader: ctx.Config.DelegatingLeader)
            .ConfigureAwait(false);
        valSw.Stop();

        var guardErrors = new List<string>(validation.Errors);
        if (validation.IsValid && validation.Plan is not null && ctx.Config.ExtraPlanGuard is not null)
        {
            var extraErrors = ctx.Config.ExtraPlanGuard(validation.Plan);
            if (extraErrors.Count > 0)
            {
                guardErrors.AddRange(extraErrors);
            }
        }

        if (validation.IsValid && validation.Plan is not null && guardErrors.Count == 0)
        {
            if (ctx.Config.RejectEmptyActions && validation.Plan.Actions.Count == 0)
            {
                ctx.FailureMessage = ctx.Config.EmptyActionsMessage ?? "No actionable items were produced.";
                return AgentLoopState.Failed;
            }

            ctx.Steps.Add(new AgentTraceStep(
                ctx.StepNumber++,
                AgentTraceStepKind.Validation,
                "ActionPlanValidator",
                valSw.ElapsedMilliseconds,
                ctx.Config.ValidationInputSummary,
                $"Passed ({validation.Plan.Actions.Count} {ctx.Config.ValidationPassedNoun})",
                Succeeded: true));

            ctx.ValidatedPlan = validation.Plan;
            return AgentLoopState.Completed;
        }

        ctx.LastErrors = guardErrors;
        ctx.Steps.Add(new AgentTraceStep(
            ctx.StepNumber++,
            AgentTraceStepKind.Validation,
            "ActionPlanValidator",
            valSw.ElapsedMilliseconds,
            ctx.Config.ValidationInputSummary,
            $"Blocked ({guardErrors.Count} error(s)): {Truncate(string.Join("; ", guardErrors), 180)}",
            Succeeded: false));

        if (ctx.RetryCount >= ctx.Config.Options.MaxValidationRetries)
        {
            ctx.FailureMessage = ctx.Config.IncludeRetryCountInMaxFailure
                ? $"{ctx.Config.MaxRetriesFailurePrefix} after {ctx.RetryCount} retries: {string.Join(" | ", ctx.LastErrors)}"
                : $"{ctx.Config.MaxRetriesFailurePrefix}{string.Join(" | ", ctx.LastErrors)}";
            return AgentLoopState.Failed;
        }

        return AgentLoopState.ScheduleRepair;
    }

    private static AgentLoopState ExecuteScheduleRepair(LoopContext ctx)
    {
        ctx.TransitionCount++;
        ctx.RetryCount++;
        AgentTelemetry.LlmRetriesTotal.Add(1, new KeyValuePair<string, object?>("gen_ai.request.model", ctx.ActiveModel));

        var repairPrompt = ctx.Config.RepairPromptBuilder is not null
            ? ctx.Config.RepairPromptBuilder(ctx.LastErrors)
            : PromptRegistry.BuildDefaultRepairPrompt(ctx.LastErrors);

        ctx.Steps.Add(new AgentTraceStep(
            ctx.StepNumber++,
            AgentTraceStepKind.Retry,
            $"Retry #{ctx.RetryCount}",
            DurationMs: 0,
            $"Feeding {ctx.LastErrors.Count} validation error(s) back to LLM",
            ctx.Config.RetryOutputSummary,
            Succeeded: true));

        ctx.Config.Messages.Add(new LlmMessage(LlmRole.Assistant, ctx.LastResponse?.Content ?? string.Empty,
            ReasoningContent: ctx.LastResponse?.ReasoningContent));
        ctx.Config.Messages.Add(new LlmMessage(LlmRole.User, repairPrompt));
        return AgentLoopState.PrepareTurn;
    }

    internal static int TrimContextWindowIfNeeded(List<LlmMessage> messages, int maxContextChars)
    {
        var totalChars = messages.Sum(MeasureMessageChars);
        if (totalChars <= maxContextChars)
        {
            return 0;
        }

        var modifiedOrRemoved = 0;

        // 1. Evict oldest protocol-atomic groups from messages[2..] without splitting Assistant(tool_calls) from Tool responses.
        if (messages.Count > 3)
        {
            var groups = BuildAtomicGroups(messages, startIndex: 2);
            var removedMessages = 0;
            var groupIndex = 0;
            while (totalChars > maxContextChars && groupIndex < groups.Count - 1)
            {
                var group = groups[groupIndex++];
                totalChars -= group.CharCount;
                removedMessages += group.Length;
            }

            if (removedMessages > 0)
            {
                messages.RemoveRange(2, removedMessages);
                modifiedOrRemoved += removedMessages;
            }
        }

        // 2. Single-payload guard: if a remaining oversized Tool response or User transcript still exceeds maxContextChars,
        // truncate its body cleanly instead of sending an over-limit payload that triggers HTTP 400.
        if (totalChars > maxContextChars)
        {
            const string suffix = "\n...[truncated to fit context window]";
            for (var i = messages.Count - 1; i >= 1 && totalChars > maxContextChars; i--)
            {
                var msg = messages[i];
                if (msg.Role is not (LlmRole.Tool or LlmRole.User) || string.IsNullOrEmpty(msg.Content))
                {
                    continue;
                }

                var excess = totalChars - maxContextChars;
                var minKeep = msg.Role == LlmRole.Tool ? 0 : Math.Min(512, msg.Content.Length);
                var targetLen = Math.Max(minKeep, msg.Content.Length - excess - suffix.Length);
                if (targetLen < msg.Content.Length)
                {
                    var oldLen = msg.Content.Length;
                    if (targetLen > 0 && char.IsHighSurrogate(msg.Content[targetLen - 1]))
                    {
                        targetLen--;
                    }

                    var truncated = msg.Role == LlmRole.Tool
                        ? TruncateToolOutput(msg.Content, oldLen - excess)
                        : msg.Content[..targetLen] + suffix;
                    if (truncated.Length >= oldLen)
                    {
                        continue;
                    }
                    messages[i] = msg with { Content = truncated };
                    totalChars -= oldLen - truncated.Length;
                    modifiedOrRemoved++;
                }
            }
        }

        return modifiedOrRemoved;
    }

    private static string TruncateToolOutput(string content, int available)
    {
        // JSON escaping can expand the preview. Fit the serialized payload to the actual budget.
        var result = """{"truncated":true}""";
        var low = 0;
        var high = Math.Min(content.Length, available);
        while (low <= high)
        {
            var mid = low + (high - low) / 2;
            var length = mid > 0 && char.IsHighSurrogate(content[mid - 1]) ? mid - 1 : mid;
            var preview = content[..length] + " [truncated to fit context window]";
            var candidate = JsonSerializer.Serialize(new { truncated = true, preview }, TruncatedToolJsonOptions);
            if (candidate.Length <= available)
            {
                result = candidate;
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }

        return result;
    }

    private static readonly JsonSerializerOptions TruncatedToolJsonOptions = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static IReadOnlyList<LlmToolDefinition> GetAvailableTools(LoopContext ctx) =>
        ctx.Config.ReadTools is { } readTools && ctx.ToolRounds < ctx.Config.Options.MaxToolRounds
            ? readTools.Definitions
            : [];

    private static int EstimatePrompt(IReadOnlyList<LlmMessage> messages, IReadOnlyList<LlmToolDefinition> tools) =>
        TokenEstimator.EstimateMessages(messages) + (tools.Count == 0
            ? TokenEstimator.EstimateText(PromptRegistry.ActionPlanJsonSchema)
            : tools.Sum(tool => TokenEstimator.EstimateText(tool.Name)
                + TokenEstimator.EstimateText(tool.Description) + TokenEstimator.EstimateText(tool.ParametersSchemaJson)));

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

    private static string Truncate(string value, int maxLen) =>
        value.Length <= maxLen ? value : value[..maxLen] + "...";

    private sealed class LoopContext
    {
        public LoopContext(AgentLoopRequest config, CancellationToken runToken, TimeSpan maxDuration)
        {
            Config = config;
            RunToken = runToken;
            MaxDuration = maxDuration;
            ActiveModel = config.Client.ModelName;
            MaxToolCallsPerRound = Math.Max(1, config.Options.MaxToolCallsPerRound);
            MaxTotalTokens = Math.Max(512, config.Options.MaxTotalTokens);
            MaxContextChars = Math.Max(2_000, config.Options.MaxContextChars);
        }

        public AgentLoopRequest Config { get; }
        public CancellationToken RunToken { get; }
        public TimeSpan MaxDuration { get; }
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
        public bool LastAllowTools { get; set; }
        public AgentActionPlan? ValidatedPlan { get; set; }
        public string? FailureMessage { get; set; }
        public IReadOnlyList<string> LastErrors { get; set; } = [];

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
}
