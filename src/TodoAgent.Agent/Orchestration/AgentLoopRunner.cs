using System.Data.Common;
using System.Diagnostics;
using System.Text.Json;
using TodoAgent.Agent.Llm;
using TodoAgent.Agent.Observability;

namespace TodoAgent.Agent.Orchestration;

/// <summary>
/// Explicit finite state machine driving multi-turn tool calling, validation, and repair retries.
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

        var ctx = new AgentLoopContext(config, budgetCts.Token);

        try
        {
            while (ctx.State is not (AgentLoopState.Completed or AgentLoopState.Failed))
            {
                ctx.RunToken.ThrowIfCancellationRequested();
                ctx.TransitionCount++;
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
            return AgentRunResult.Failure(ctx.FailureMessage ?? "Agent execution failed.", ctx.BuildTrace(), ctx.LastErrors);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Failure("Cancelled", "User cancelled request",
                "Execution stopped before applying any changes", config.CancelledMessage);
        }
        catch (OperationCanceledException) when (budgetCts.IsCancellationRequested)
        {
            return Failure("TimeBudgetExceeded", $"Budget={maxDuration.TotalSeconds:F1}s",
                "Global wall-clock timeout reached",
                $"{config.FailureMessagePrefix}global execution timeout ({maxDuration.TotalSeconds:F0}s) exceeded.");
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or TimeoutException
            or HttpRequestException or InvalidOperationException or DbException or IOException)
        {
            return Failure(ex.GetType().Name, "LLM/DB runtime error", Truncate(ex.Message, 200),
                $"{config.FailureMessagePrefix}{ex.Message}", ex.Message);
        }

        AgentRunResult Failure(string name, string input, string output, string message, string? status = null)
        {
            ctx.TotalSw.Stop();
            rootActivity?.SetStatus(ActivityStatusCode.Error, status ?? name);
            ctx.AddStep(AgentTraceStepKind.Error, name, 0, input, output, succeeded: false);
            return AgentRunResult.Failure(message, ctx.BuildTrace());
        }
    }

    private static AgentLoopState ExecutePrepareTurn(AgentLoopContext ctx)
    {
        var trimmedCount = AgentContextWindow.TrimContextWindowIfNeeded(ctx.Config.Messages, ctx.MaxContextChars);
        if (trimmedCount > 0)
        {
            ctx.AddStep(AgentTraceStepKind.Validation, "ContextWindowTrim", 0,
                $"Budget={ctx.MaxContextChars} chars", $"Trimmed/truncated {trimmedCount} context message(s)", succeeded: true);
        }

        if (ctx.Config.Messages.Sum(AgentContextWindow.MeasureMessageChars) > ctx.MaxContextChars)
        {
            ctx.FailureMessage = "Agent context is too large to fit without dropping required conversation state.";
            ctx.AddStep(AgentTraceStepKind.Error, "ContextWindowExceeded", 0,
                $"Limit={ctx.MaxContextChars} chars", ctx.FailureMessage, succeeded: false);
            return AgentLoopState.Failed;
        }

        var estimatedNextPrompt = AgentContextWindow.EstimatePrompt(ctx.Config.Messages, ctx.GetAvailableTools());
        ctx.RemainingOutputTokens = ctx.MaxTotalTokens - ctx.PromptTokens - ctx.CompletionTokens - estimatedNextPrompt;
        if (ctx.RemainingOutputTokens <= 0)
        {
            ctx.AddStep(AgentTraceStepKind.Error, "TokenBudgetExceeded", 0,
                $"Used={ctx.PromptTokens + ctx.CompletionTokens}, NextEst={estimatedNextPrompt}, Budget={ctx.MaxTotalTokens}",
                "Aborted pre-flight to enforce global token budget", succeeded: false);
            ctx.FailureMessage = $"Agent execution halted: token budget ({ctx.MaxTotalTokens}) exceeded.";
            return AgentLoopState.Failed;
        }

        return AgentLoopState.InvokeLlm;
    }

    private static async Task<AgentLoopState> ExecuteInvokeLlmAsync(AgentLoopContext ctx)
    {
        var tools = ctx.GetAvailableTools();
        var allowTools = tools.Count > 0;
        var request = new LlmCompletionRequest(
            Messages: ctx.Config.Messages,
            Tools: tools,
            Temperature: ctx.Config.Temperature,
            ResponseFormatJsonObject: !allowTools,
            OnStreamChunk: ctx.Config.OnStreamChunk,
            ResponseJsonSchema: allowTools ? null : PromptRegistry.ActionPlanJsonSchema,
            ResponseSchemaName: allowTools ? null : PromptRegistry.ActionPlanSchemaName,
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
        RecordUsage(ctx, tools, response, llmActivity);

        llmActivity?.SetTag("gen_ai.response.finish_reasons", response.FinishReason ?? "stop");
        llmActivity?.SetTag("llm.duration_ms", llmSw.ElapsedMilliseconds);
        llmActivity?.SetTag("llm.tool_calls", response.ToolCalls.Count);

        ctx.LastResponse = response;
        ctx.LastLlmElapsedMs = llmSw.ElapsedMilliseconds;

        return response.HasToolCalls && allowTools && ctx.Config.ReadTools is not null
            ? AgentLoopState.ExecuteTools
            : AgentLoopState.ValidatePlan;
    }

    private static async Task<AgentLoopState> ExecuteToolsAsync(AgentLoopContext ctx)
    {
        var response = ctx.LastResponse!;
        var readTools = ctx.Config.ReadTools!;

        ctx.ToolRounds++;
        var acceptedCalls = response.ToolCalls.Take(ctx.MaxToolCallsPerRound).ToList();
        var droppedCalls = response.ToolCalls.Skip(ctx.MaxToolCallsPerRound).ToList();

        ctx.AddStep(
            AgentTraceStepKind.LlmCall,
            $"{ctx.Config.ToolRoundStepPrefix}{ctx.ToolRounds})",
            ctx.LastLlmElapsedMs,
            $"Messages={ctx.Config.Messages.Count}",
            droppedCalls.Count == 0
                ? $"Requested {acceptedCalls.Count} tool call(s): {string.Join(", ", acceptedCalls.Select(t => t.Name))}"
                : $"Requested {response.ToolCalls.Count} tool call(s), capped at {ctx.MaxToolCallsPerRound}",
            succeeded: true);

        ctx.Config.Messages.Add(new LlmMessage(
            LlmRole.Assistant, response.Content, response.ToolCalls, ReasoningContent: response.ReasoningContent));

        var toolOutcomes = await Task.WhenAll(acceptedCalls.Select(async toolCall =>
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
        })).ConfigureAwait(false);

        foreach (var (toolCall, toolResult, elapsedMs) in toolOutcomes)
        {
            ctx.AddStep(AgentTraceStepKind.ToolCall, toolCall.Name, elapsedMs,
                Truncate(toolCall.ArgumentsJson, 120), toolResult.OutputSummary, toolResult.Succeeded);
            ctx.Config.Messages.Add(new LlmMessage(LlmRole.Tool, toolResult.JsonPayload, ToolCallId: toolCall.Id, ToolName: toolCall.Name));
        }

        foreach (var dropped in droppedCalls)
        {
            var errJson = JsonSerializer.Serialize(new { error = $"Exceeded per-round tool call limit ({ctx.MaxToolCallsPerRound})." });
            ctx.AddStep(AgentTraceStepKind.ToolCall, dropped.Name, 0,
                Truncate(dropped.ArgumentsJson, 120), $"Skipped: per-round cap ({ctx.MaxToolCallsPerRound}) exceeded", succeeded: false);
            ctx.Config.Messages.Add(new LlmMessage(LlmRole.Tool, errJson, ToolCallId: dropped.Id, ToolName: dropped.Name));
        }

        return AgentLoopState.PrepareTurn;
    }

    private static async Task<AgentLoopState> ExecuteValidatePlanAsync(AgentLoopContext ctx)
    {
        var response = ctx.LastResponse!;
        var inputSummary = string.IsNullOrEmpty(ctx.Config.PlanInputSummary)
            ? $"Messages={ctx.Config.Messages.Count}"
            : ctx.Config.PlanInputSummary;

        ctx.AddStep(
            AgentTraceStepKind.LlmCall,
            ctx.RetryCount == 0 ? ctx.Config.PlanStepName : $"LLM Repair Attempt #{ctx.RetryCount}",
            ctx.LastLlmElapsedMs,
            inputSummary,
            $"Received {(response.Content?.Length ?? 0)} chars",
            !string.IsNullOrWhiteSpace(response.Content));

        var valSw = Stopwatch.StartNew();
        var validation = await ctx.Config.Validator
            .ValidateAsync(response.Content, ctx.RunToken, delegatingLeader: ctx.Config.DelegatingLeader)
            .ConfigureAwait(false);
        valSw.Stop();

        var guardErrors = new List<string>(validation.Errors);
        if (validation.IsValid && validation.Plan is not null && ctx.Config.ExtraPlanGuard is not null)
        {
            guardErrors.AddRange(ctx.Config.ExtraPlanGuard(validation.Plan));
        }

        if (validation.IsValid && validation.Plan is not null && guardErrors.Count == 0)
        {
            if (ctx.Config.RejectEmptyActions && validation.Plan.Actions.Count == 0)
            {
                ctx.FailureMessage = ctx.Config.EmptyActionsMessage ?? "No actionable items were produced.";
                return AgentLoopState.Failed;
            }

            ctx.AddStep(AgentTraceStepKind.Validation, "ActionPlanValidator", valSw.ElapsedMilliseconds,
                ctx.Config.ValidationInputSummary, $"Passed ({validation.Plan.Actions.Count} {ctx.Config.ValidationPassedNoun})", succeeded: true);
            ctx.ValidatedPlan = validation.Plan;
            return AgentLoopState.Completed;
        }

        ctx.LastErrors = guardErrors;
        ctx.AddStep(AgentTraceStepKind.Validation, "ActionPlanValidator", valSw.ElapsedMilliseconds,
            ctx.Config.ValidationInputSummary, $"Blocked ({guardErrors.Count} error(s)): {Truncate(string.Join("; ", guardErrors), 180)}", succeeded: false);

        if (ctx.RetryCount >= ctx.Config.Options.MaxValidationRetries)
        {
            ctx.FailureMessage = ctx.Config.IncludeRetryCountInMaxFailure
                ? $"{ctx.Config.MaxRetriesFailurePrefix} after {ctx.RetryCount} retries: {string.Join(" | ", ctx.LastErrors)}"
                : $"{ctx.Config.MaxRetriesFailurePrefix}{string.Join(" | ", ctx.LastErrors)}";
            return AgentLoopState.Failed;
        }

        return AgentLoopState.ScheduleRepair;
    }

    private static AgentLoopState ExecuteScheduleRepair(AgentLoopContext ctx)
    {
        ctx.RetryCount++;
        AgentTelemetry.LlmRetriesTotal.Add(1, new KeyValuePair<string, object?>("gen_ai.request.model", ctx.ActiveModel));

        var repairPrompt = ctx.Config.RepairPromptBuilder is not null
            ? ctx.Config.RepairPromptBuilder(ctx.LastErrors)
            : PromptRegistry.BuildDefaultRepairPrompt(ctx.LastErrors);

        ctx.AddStep(AgentTraceStepKind.Retry, $"Retry #{ctx.RetryCount}", 0,
            $"Feeding {ctx.LastErrors.Count} validation error(s) back to LLM", ctx.Config.RetryOutputSummary, succeeded: true);

        ctx.Config.Messages.Add(new LlmMessage(
            LlmRole.Assistant, ctx.LastResponse?.Content ?? string.Empty, ReasoningContent: ctx.LastResponse?.ReasoningContent));
        ctx.Config.Messages.Add(new LlmMessage(LlmRole.User, repairPrompt));
        return AgentLoopState.PrepareTurn;
    }

    private static void RecordUsage(
        AgentLoopContext ctx, IReadOnlyList<LlmToolDefinition> tools, LlmCompletionResponse response, Activity? activity)
    {
        int promptTokens;
        int completionTokens;
        if (response.Usage is not null)
        {
            promptTokens = response.Usage.PromptTokens;
            completionTokens = response.Usage.CompletionTokens;
            ctx.AnyTokensEstimated |= response.Usage.IsEstimated;
        }
        else
        {
            promptTokens = AgentContextWindow.EstimatePrompt(ctx.Config.Messages, tools);
            completionTokens = TokenEstimator.EstimateText(response.Content)
                + TokenEstimator.EstimateText(response.ReasoningContent)
                + response.ToolCalls.Sum(call => TokenEstimator.EstimateText(call.Name) + TokenEstimator.EstimateText(call.ArgumentsJson));
            ctx.AnyTokensEstimated = true;
        }

        ctx.PromptTokens += promptTokens;
        ctx.CompletionTokens += completionTokens;
        activity?.SetTag("gen_ai.usage.input_tokens", promptTokens);
        activity?.SetTag("gen_ai.usage.output_tokens", completionTokens);
        AgentTelemetry.LlmTokensTotal.Add(promptTokens + completionTokens, new KeyValuePair<string, object?>("gen_ai.request.model", ctx.ActiveModel));
    }

    private static string Truncate(string value, int maxLen) =>
        value.Length <= maxLen ? value : value[..maxLen] + "...";
}
