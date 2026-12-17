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
    int MaxValidationRetries = 2,
    int MaxToolCallsPerRound = 6,
    int MaxTotalTokens = 32_000,
    int MaxContextChars = 48_000,
    TimeSpan? MaxTotalDuration = null);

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

    public Task<AgentRunResult> PlanAsync(
        string userPrompt,
        CancellationToken cancellationToken = default,
        IProgress<string>? onStreamChunk = null)
    {
        if (string.IsNullOrWhiteSpace(userPrompt))
        {
            var emptyTrace = new AgentTrace(
                ModeName: _llmClient.ModeName,
                ModelName: _llmClient.ModelName,
                TotalDurationMs: 0,
                RetryCount: 0,
                EstimatedPromptTokens: 0,
                EstimatedCompletionTokens: 0,
                TokensAreEstimated: true,
                Steps: []);
            return Task.FromResult(AgentRunResult.Failure(
                "Please enter an instruction for the planning agent.",
                emptyTrace));
        }

        var today = DomainRules.GetLocalToday(_timeProvider);
        var messages = new List<LlmMessage>
        {
            new(LlmRole.System, BuildSystemPrompt(today)),
            new(LlmRole.User, userPrompt.Trim()),
        };

        return AgentLoopRunner.RunAsync(
            new AgentLoopRequest(
                Client: _llmClient,
                Validator: _validator,
                Options: _options,
                Messages: messages,
                Temperature: 0.2,
                ReadTools: _readTools,
                OnStreamChunk: onStreamChunk),
            cancellationToken);
    }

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
}
