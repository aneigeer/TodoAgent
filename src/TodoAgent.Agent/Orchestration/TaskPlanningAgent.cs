using System.Diagnostics;
using System.Globalization;
using TodoAgent.Agent.Llm;
using TodoAgent.Agent.Tools;
using TodoAgent.Agent.Validation;
using TodoAgent.Domain.Abstractions;
using TodoAgent.Domain.Models;
using TodoAgent.Domain.Team;
using TodoAgent.Domain.Validation;

namespace TodoAgent.Agent.Orchestration;

public sealed record TaskPlanningAgentOptions(
    int MaxToolRounds = 4,
    int MaxValidationRetries = 2);

/// <summary>
/// Deterministic planning state machine:
/// Read context via read-only Tools -> Generate JSON ActionPlan -> Validate via Guardrail Gate
/// (retrying with structured error feedback up to MaxValidationRetries) -> Output Plan + AgentTrace.
/// </summary>
public sealed class TaskPlanningAgent
{
    private readonly ILlmClient _llmClient;
    private readonly TodoReadTools _readTools;
    private readonly ActionPlanValidator _validator;
    private readonly ITodoReadRepository? _readRepository;
    private readonly TimeProvider _timeProvider;
    private readonly TaskPlanningAgentOptions _options;

    public TaskPlanningAgent(
        ILlmClient llmClient,
        TodoReadTools readTools,
        ActionPlanValidator validator,
        TimeProvider? timeProvider = null,
        TaskPlanningAgentOptions? options = null,
        ITodoReadRepository? readRepository = null)
    {
        ArgumentNullException.ThrowIfNull(llmClient);
        ArgumentNullException.ThrowIfNull(readTools);
        ArgumentNullException.ThrowIfNull(validator);

        _llmClient = llmClient;
        _readTools = readTools;
        _validator = validator;
        _readRepository = readRepository;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _options = options ?? new TaskPlanningAgentOptions();
    }

    public Task<AgentRunResult> PlanNoteAsync(TodoItem task, string text, CancellationToken cancellationToken = default)
        => NoteChecklistPlanner.PlanAsync(_llmClient, _validator, task, text, cancellationToken);

    public Task<AgentRunResult> PlanMeetingTranscriptAsync(
        string transcript,
        CancellationToken cancellationToken = default,
        TeamMember? delegatingLeader = null)
        => MeetingTranscriptPlanner.PlanAsync(
            _llmClient,
            _readRepository ?? _readTools.ReadRepository,
            _validator,
            _timeProvider,
            _options,
            transcript,
            delegatingLeader,
            cancellationToken);

    public Task<AgentRunResult> PlanTeamDelegationAsync(
        string goalPrompt,
        TeamMember leader,
        CancellationToken cancellationToken = default)
        => TeamDelegationPlanner.PlanAsync(
            _llmClient,
            _readTools,
            _validator,
            _timeProvider,
            _options,
            goalPrompt,
            leader,
            cancellationToken);

    public async Task<AgentRunResult> PlanAsync(
        string userPrompt,
        CancellationToken cancellationToken = default)
    {
        var totalSw = Stopwatch.StartNew();
        var steps = new List<AgentTraceStep>();
        var stepNumber = 1;
        var retryCount = 0;
        var promptTokens = 0;
        var completionTokens = 0;
        var tokensEstimated = true;
        var activeModel = _llmClient.ModelName;

        if (string.IsNullOrWhiteSpace(userPrompt))
        {
            totalSw.Stop();
            return AgentRunResult.Failure(
                "Please enter an instruction for the planning agent.",
                BuildTrace(activeModel, totalSw.ElapsedMilliseconds, retryCount, promptTokens, completionTokens, tokensEstimated, steps));
        }

        var today = DomainRules.GetLocalToday(_timeProvider);
        var messages = new List<LlmMessage>
        {
            new(LlmRole.System, BuildSystemPrompt(today)),
            new(LlmRole.User, userPrompt.Trim()),
        };

        try
        {
            var toolRounds = 0;
            IReadOnlyList<string> lastValidationErrors = [];

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var llmSw = Stopwatch.StartNew();
                var allowTools = toolRounds < _options.MaxToolRounds;
                var request = new LlmCompletionRequest(
                    Messages: messages,
                    Tools: allowTools ? _readTools.Definitions : [],
                    Temperature: 0.2);

                var response = await _llmClient.CompleteAsync(request, cancellationToken).ConfigureAwait(false);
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
                    promptTokens += EstimateMessageTokens(messages);
                    completionTokens += EstimateTextTokens(response.Content ?? string.Empty);
                }

                if (response.HasToolCalls && allowTools)
                {
                    toolRounds++;
                    steps.Add(new AgentTraceStep(
                        stepNumber++,
                        AgentTraceStepKind.LlmCall,
                        $"LLM Round (Tool Request #{toolRounds})",
                        llmSw.ElapsedMilliseconds,
                        $"Messages={messages.Count}",
                        $"Requested {response.ToolCalls.Count} tool call(s): {string.Join(", ", response.ToolCalls.Select(t => t.Name))}",
                        Succeeded: true));

                    messages.Add(new LlmMessage(LlmRole.Assistant, response.Content, response.ToolCalls));

                    foreach (var toolCall in response.ToolCalls)
                    {
                        var toolSw = Stopwatch.StartNew();
                        var toolResult = await _readTools.ExecuteAsync(toolCall, cancellationToken).ConfigureAwait(false);
                        toolSw.Stop();

                        steps.Add(new AgentTraceStep(
                            stepNumber++,
                            AgentTraceStepKind.ToolCall,
                            toolCall.Name,
                            toolSw.ElapsedMilliseconds,
                            Truncate(toolCall.ArgumentsJson, 120),
                            toolResult.OutputSummary,
                            Succeeded: toolResult.Succeeded));

                        messages.Add(new LlmMessage(
                            Role: LlmRole.Tool,
                            Content: toolResult.JsonPayload,
                            ToolCallId: toolCall.Id,
                            ToolName: toolCall.Name));
                    }

                    continue;
                }

                steps.Add(new AgentTraceStep(
                    stepNumber++,
                    AgentTraceStepKind.LlmCall,
                    retryCount == 0 ? "LLM Plan Generation" : $"LLM Repair Attempt #{retryCount}",
                    llmSw.ElapsedMilliseconds,
                    $"Messages={messages.Count}",
                    $"Received {(response.Content?.Length ?? 0)} chars",
                    Succeeded: !string.IsNullOrWhiteSpace(response.Content)));

                var valSw = Stopwatch.StartNew();
                var validation = await _validator.ValidateAsync(response.Content, cancellationToken).ConfigureAwait(false);
                valSw.Stop();

                if (validation.IsValid && validation.Plan is not null)
                {
                    steps.Add(new AgentTraceStep(
                        stepNumber++,
                        AgentTraceStepKind.Validation,
                        "ActionPlanValidator",
                        valSw.ElapsedMilliseconds,
                        "Guardrail schema & DB existence check",
                        $"Passed ({validation.Plan.Actions.Count} validated action(s))",
                        Succeeded: true));

                    totalSw.Stop();
                    return AgentRunResult.Success(
                        validation.Plan,
                        BuildTrace(activeModel, totalSw.ElapsedMilliseconds, retryCount, promptTokens, completionTokens, tokensEstimated, steps));
                }

                lastValidationErrors = validation.Errors;
                steps.Add(new AgentTraceStep(
                    stepNumber++,
                    AgentTraceStepKind.Validation,
                    "ActionPlanValidator",
                    valSw.ElapsedMilliseconds,
                    "Guardrail schema & DB existence check",
                    $"Blocked ({validation.Errors.Count} error(s)): {Truncate(string.Join("; ", validation.Errors), 180)}",
                    Succeeded: false));

                if (retryCount >= _options.MaxValidationRetries)
                {
                    totalSw.Stop();
                    return AgentRunResult.Failure(
                        $"ActionPlan failed safety validation after {retryCount} retries: {string.Join(" | ", lastValidationErrors)}",
                        BuildTrace(activeModel, totalSw.ElapsedMilliseconds, retryCount, promptTokens, completionTokens, tokensEstimated, steps),
                        lastValidationErrors);
                }

                retryCount++;
                var repairPrompt = BuildRepairPrompt(validation.Errors);
                steps.Add(new AgentTraceStep(
                    stepNumber++,
                    AgentTraceStepKind.Retry,
                    $"Retry #{retryCount}",
                    DurationMs: 0,
                    $"Feeding {validation.Errors.Count} validation error(s) back to LLM",
                    "Requesting repaired JSON ActionPlan",
                    Succeeded: true));

                messages.Add(new LlmMessage(LlmRole.Assistant, response.Content ?? string.Empty));
                messages.Add(new LlmMessage(LlmRole.User, repairPrompt));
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

            return AgentRunResult.Failure(
                "Planning was cancelled.",
                BuildTrace(activeModel, totalSw.ElapsedMilliseconds, retryCount, promptTokens, completionTokens, tokensEstimated, steps));
        }
        catch (Exception ex) when (ex is TimeoutException or HttpRequestException or InvalidOperationException)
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

            return AgentRunResult.Failure(
                $"Agent execution failed: {ex.Message}",
                BuildTrace(activeModel, totalSw.ElapsedMilliseconds, retryCount, promptTokens, completionTokens, tokensEstimated, steps));
        }
    }

    private AgentTrace BuildTrace(
        string modelName,
        long totalMs,
        int retryCount,
        int promptTokens,
        int completionTokens,
        bool tokensEstimated,
        List<AgentTraceStep> steps) =>
        new(
            ModeName: _llmClient.ModeName,
            ModelName: modelName,
            TotalDurationMs: totalMs,
            RetryCount: retryCount,
            EstimatedPromptTokens: promptTokens,
            EstimatedCompletionTokens: completionTokens,
            TokensAreEstimated: tokensEstimated,
            Steps: steps);

    private static string BuildSystemPrompt(DateOnly today)
    {
        var todayIso = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return $$"""
            You are TodoAgent, a careful local-first task planning assistant.
            Today's local date is {{todayIso}}.

            Rules:
            1. Always inspect current tasks first using the provided read-only tools (`get_workload_summary`, `list_overdue_tasks`, `search_tasks`) before proposing modifications to existing tasks.
            2. Never invent or guess a `targetTaskId`. Every `targetTaskId` MUST come verbatim from a tool result.
            3. You cannot mutate the database directly. Return ONLY a strict JSON object representing an ActionPlan for human approval:
            {
              "summary": "Concise human-readable plan summary",
              "actions": [
                {
                  "type": "Create | Update | Complete | Archive | SplitSubtasks",
                  "targetTaskId": "GUID (required except for Create; omit for Create)",
                  "title": "Optional string (required for Create)",
                  "notes": "Optional string",
                  "priority": "Low | Medium | High | Urgent",
                  "dueDate": "YYYY-MM-DD",
                  "clearDueDate": false,
                  "tags": ["optional", "tags"],
                  "subTaskTitles": ["Required for SplitSubtasks"],
                  "rationale": "Brief reason shown on the Diff review card"
                }
              ]
            }
            4. Keep changes safe and minimal: at most 10 actions per plan and at most 5 Archive actions.
            5. Respond in the same language as the user's request. Output raw JSON only with no extra commentary.
            """;
    }

    private static string BuildRepairPrompt(IReadOnlyList<string> errors) =>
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
