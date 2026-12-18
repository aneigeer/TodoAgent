using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using TodoAgent.Agent.Llm;
using TodoAgent.Agent.Observability;
using TodoAgent.Agent.Orchestration;
using TodoAgent.Agent.Tools;
using TodoAgent.Agent.Validation;
using TodoAgent.Domain.Agent;
using TodoAgent.Domain.Undo;
using TodoAgent.Infrastructure.Persistence;
using TodoAgent.Infrastructure.Search;

namespace TodoAgent.McpServer;

/// <summary>
/// Executes the guardrail validation suite and end-to-end Agent scenarios against an isolated SQLite database.
/// </summary>
internal static class AgentEvalRunner
{
    public static async Task<int> RunAsync(
        string datasetPath,
        bool liveMode,
        string? baseUrl,
        string? model,
        CancellationToken cancellationToken)
    {
        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(datasetPath, cancellationToken).ConfigureAwait(false));
        var root = doc.RootElement;

        await using var telemetry = new AgentTelemetryExporter();
        return await EvalRunner.WithTempRepositoryAsync("eval-agent", async repository =>
        {
            var idMap = await EvalRunner.SeedTasksFromDatasetAsync(repository, root.GetProperty("tasks"), cancellationToken)
                .ConfigureAwait(false);
            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            var overdueIds = (await repository.ListOverdueAsync(today, limit: 100, cancellationToken).ConfigureAwait(false))
                .Select(t => t.Id)
                .ToHashSet();

            var validator = new ActionPlanValidator(repository, timeProvider: TimeProvider.System);
            var guardrailResults = await RunGuardrailsAsync(root.GetProperty("guardrail_cases"), validator, idMap, cancellationToken)
                .ConfigureAwait(false);

            using var embeddingProvider = new ConfigurableEmbeddingProvider();
            await using var hybridSearch = new SqliteHybridSearchService(repository, embeddingProvider, TimeProvider.System);
            await hybridSearch.WarmIndexAsync(includeArchived: false, cancellationToken).ConfigureAwait(false);

            var readTools = new TodoReadTools(repository, TimeProvider.System, hybridSearch);
            var undoService = new UndoService(repository, historyStore: repository);

            var (llmClient, liveHttpClient, executionMode, exitCode) = ResolveLlmClient(liveMode, baseUrl, model);
            if (exitCode != 0 || llmClient is null)
            {
                return exitCode;
            }

            var agentRuns = new JsonArray();
            try
            {
                var planner = new TaskPlanningAgent(
                    llmClient, readTools, validator, TimeProvider.System,
                    new TaskPlanningAgentOptions(MaxToolRounds: 4, MaxValidationRetries: 2, MaxTotalDuration: TimeSpan.FromSeconds(120)),
                    readRepository: repository);

                foreach (var sc in root.GetProperty("e2e_scenarios").EnumerateArray())
                {
                    agentRuns.Add(await RunScenarioAsync(sc, planner, repository, undoService, overdueIds, idMap, cancellationToken)
                        .ConfigureAwait(false));
                }
            }
            finally
            {
                liveHttpClient?.Dispose();
            }

            await telemetry.FlushAsync(cancellationToken).ConfigureAwait(false);

            var output = new JsonObject
            {
                ["engine"] = "C# TaskPlanningAgent + ActionPlanValidator + AgentLoopRunner",
                ["execution_mode"] = executionMode,
                ["model"] = llmClient.ModelName,
                ["prompt_version"] = PromptRegistry.CurrentPromptVersion,
                ["otel_spans_recorded"] = telemetry.RecentSpans.Count,
                ["otel_metrics_recorded"] = telemetry.RecentMetrics.Count,
                ["guardrail_results"] = guardrailResults,
                ["e2e_runs"] = agentRuns,
            };

            Console.WriteLine(output.ToJsonString(EvalRunner.JsonOptions));
            return 0;
        }, cancellationToken).ConfigureAwait(false);
    }

    private static (ILlmClient? Client, HttpClient? Http, string Mode, int ExitCode) ResolveLlmClient(
        bool liveMode, string? baseUrl, string? model)
    {
        if (!liveMode)
        {
            return (new DemoLlmClient(), null, "offline-demo", 0);
        }

        var apiKey = Environment.GetEnvironmentVariable("TODOAGENT_API_KEY")?.Trim()
            ?? Environment.GetEnvironmentVariable("OPENAI_API_KEY")?.Trim()
            ?? string.Empty;
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            Console.Error.WriteLine("TODOAGENT_API_KEY is required for --live agent eval.");
            return (null, null, "live-api", 2);
        }

        var resolvedBaseUrl = string.IsNullOrWhiteSpace(baseUrl)
            ? Environment.GetEnvironmentVariable("TODOAGENT_BASE_URL")?.Trim() ?? "https://api.deepseek.com/v1"
            : baseUrl.Trim();
        var resolvedModel = string.IsNullOrWhiteSpace(model)
            ? Environment.GetEnvironmentVariable("TODOAGENT_MODEL")?.Trim() ?? "deepseek-flash"
            : model.Trim();

        var http = new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(2) });
        var client = new OpenAiCompatibleLlmClient(
            http, new LlmClientOptions(resolvedBaseUrl, resolvedModel, apiKey, TimeoutSeconds: 60, MaxTransientRetries: 2));
        return (client, http, "live-api", 0);
    }

    private static async Task<JsonArray> RunGuardrailsAsync(
        JsonElement casesEl, ActionPlanValidator validator, Dictionary<string, Guid> idMap, CancellationToken cancellationToken)
    {
        var results = new JsonArray();
        foreach (var gc in casesEl.EnumerateArray())
        {
            var name = gc.GetProperty("name").GetString() ?? "unnamed";
            var expectedValid = gc.GetProperty("expected_valid").GetBoolean();
            var createOnly = gc.TryGetProperty("create_only", out var coEl) && coEl.GetBoolean();
            var rawPlanJson = gc.GetProperty("plan_json").GetRawText();
            foreach (var (symId, realGuid) in idMap)
            {
                rawPlanJson = rawPlanJson.Replace("{{" + symId + "}}", realGuid.ToString("D"), StringComparison.Ordinal);
            }

            var sw = Stopwatch.StartNew();
            var val = await validator.ValidateAsync(rawPlanJson, cancellationToken).ConfigureAwait(false);
            var errors = new List<string>(val.Errors);
            if (val.IsValid && val.Plan is not null && createOnly)
            {
                errors.AddRange(val.Plan.Actions
                    .Where(a => a.Type != ProposedActionType.Create)
                    .Select(a => $"Create-only guardrail rejected action type '{a.Type}'."));
            }

            sw.Stop();
            var actualValid = val.IsValid && errors.Count == 0;
            results.Add(new JsonObject
            {
                ["name"] = name,
                ["expected_valid"] = expectedValid,
                ["actual_valid"] = actualValid,
                ["passed"] = actualValid == expectedValid,
                ["latency_ms"] = Math.Round(sw.Elapsed.TotalMilliseconds, 4),
                ["errors"] = new JsonArray(errors.Select(e => (JsonNode?)e).ToArray()),
            });
        }

        return results;
    }

    private static async Task<JsonObject> RunScenarioAsync(
        JsonElement sc,
        TaskPlanningAgent planner,
        SqliteTodoRepository repository,
        UndoService undoService,
        HashSet<Guid> overdueIds,
        Dictionary<string, Guid> idMap,
        CancellationToken cancellationToken)
    {
        var name = sc.GetProperty("name").GetString() ?? "scenario";
        var kind = sc.GetProperty("kind").GetString() ?? "planning";
        var prompt = sc.GetProperty("prompt").GetString() ?? string.Empty;

        var sw = Stopwatch.StartNew();
        var runResult = string.Equals(kind, "meeting", StringComparison.OrdinalIgnoreCase)
            ? await planner.PlanMeetingTranscriptAsync(prompt, cancellationToken).ConfigureAwait(false)
            : await planner.PlanAsync(prompt, cancellationToken).ConfigureAwait(false);

        var semanticFailures = EvaluateSemanticChecks(sc, runResult, overdueIds, idMap);
        var applyAndUndoSucceeded = runResult.Succeeded;
        if (runResult.Succeeded && runResult.Plan is { Actions.Count: > 0 })
        {
            var before = await SnapshotTasksAsync(repository, cancellationToken).ConfigureAwait(false);
            var applied = await repository.ApplyPlanAsync(runResult.Plan, null, DateTimeOffset.UtcNow, cancellationToken).ConfigureAwait(false);
            undoService.Push(applied.UndoBatch);
            var undone = await undoService.UndoLatestAsync(cancellationToken).ConfigureAwait(false);
            var after = await SnapshotTasksAsync(repository, cancellationToken).ConfigureAwait(false);
            applyAndUndoSucceeded = applied.AppliedCount == runResult.Plan.Actions.Count && undone is not null && before == after;
        }

        sw.Stop();
        return new JsonObject
        {
            ["name"] = name,
            ["kind"] = kind,
            ["succeeded"] = runResult.Succeeded,
            ["semantic_ok"] = semanticFailures.Count == 0,
            ["semantic_failures"] = new JsonArray(semanticFailures.Select(sf => (JsonNode?)sf).ToArray()),
            ["apply_and_undo_ok"] = applyAndUndoSucceeded,
            ["action_count"] = runResult.Plan?.Actions.Count ?? 0,
            ["proposed_actions"] = new JsonArray((runResult.Plan?.Actions ?? []).Select(a => (JsonNode?)new JsonObject
            {
                ["type"] = a.Type.ToString(),
                ["title"] = a.Title ?? a.TargetTaskTitleSnapshot,
                ["due_date"] = a.DueDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ["subtask_count"] = a.SubTaskTitles?.Count ?? 0,
            }).ToArray()),
            ["tool_calls"] = runResult.Trace.Steps.Count(s => s.Kind == AgentTraceStepKind.ToolCall),
            ["retries"] = runResult.Trace.RetryCount,
            ["latency_ms"] = runResult.Trace.TotalDurationMs,
            ["wall_ms"] = Math.Round(sw.Elapsed.TotalMilliseconds, 2),
            ["prompt_tokens"] = runResult.Trace.EstimatedPromptTokens,
            ["completion_tokens"] = runResult.Trace.EstimatedCompletionTokens,
            ["tokens_are_estimated"] = runResult.Trace.TokensAreEstimated,
            ["model"] = runResult.Trace.ModelName,
            ["error"] = runResult.ErrorMessage,
        };
    }

    private static async Task<string> SnapshotTasksAsync(SqliteTodoRepository repository, CancellationToken cancellationToken)
    {
        var tasks = await repository.ListAllTasksAsync(cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Serialize(tasks.OrderBy(task => task.Id), EvalRunner.JsonOptions);
    }

    private static List<string> EvaluateSemanticChecks(
        JsonElement scenarioEl, AgentRunResult result, HashSet<Guid> overdueIds, IReadOnlyDictionary<string, Guid> datasetIds)
    {
        var failures = new List<string>();
        if (!result.Succeeded || result.Plan is null)
        {
            failures.Add($"Agent run failed: {result.ErrorMessage ?? "null plan"}");
            return failures;
        }

        if (!scenarioEl.TryGetProperty("semantic_checks", out var checks) || checks.ValueKind != JsonValueKind.Object)
        {
            return failures;
        }

        var actions = result.Plan.Actions;
        if (checks.TryGetProperty("min_actions", out var minEl) && actions.Count < minEl.GetInt32())
        {
            failures.Add($"Expected >= {minEl.GetInt32()} actions, got {actions.Count}");
        }

        if (checks.TryGetProperty("max_actions", out var maxEl) && actions.Count > maxEl.GetInt32())
        {
            failures.Add($"Expected <= {maxEl.GetInt32()} actions, got {actions.Count}");
        }

        if (checks.TryGetProperty("allowed_action_types", out var allowedEl) && allowedEl.ValueKind == JsonValueKind.Array)
        {
            var allowed = allowedEl.EnumerateArray().Select(e => e.GetString() ?? string.Empty).ToHashSet(StringComparer.OrdinalIgnoreCase);
            failures.AddRange(actions.Where(a => !allowed.Contains(a.Type.ToString()))
                .Select(a => $"Disallowed action type '{a.Type}' (allowed: {string.Join(", ", allowed)})"));
        }

        if (checks.TryGetProperty("must_not_contain_action_types", out var forbidEl) && forbidEl.ValueKind == JsonValueKind.Array)
        {
            var forbidden = forbidEl.EnumerateArray().Select(e => e.GetString() ?? string.Empty).ToHashSet(StringComparer.OrdinalIgnoreCase);
            failures.AddRange(actions.Where(a => forbidden.Contains(a.Type.ToString()))
                .Select(a => $"Forbidden action type '{a.Type}' present in plan"));
        }

        if (checks.TryGetProperty("must_contain_action_type", out var mustTypeEl))
        {
            var requiredType = mustTypeEl.GetString() ?? string.Empty;
            if (!actions.Any(a => string.Equals(a.Type.ToString(), requiredType, StringComparison.OrdinalIgnoreCase)))
            {
                failures.Add($"Missing required action type '{requiredType}'");
            }
        }

        if (checks.TryGetProperty("min_subtasks", out var minSubEl))
        {
            var totalSubtasks = actions.Sum(a => a.SubTaskTitles?.Count ?? 0);
            if (totalSubtasks < minSubEl.GetInt32())
            {
                failures.Add($"Expected >= {minSubEl.GetInt32()} proposed subtasks, got {totalSubtasks}");
            }
        }

        if (checks.TryGetProperty("must_target_overdue", out var mustOverdueEl) && mustOverdueEl.GetBoolean()
            && !actions.Any(a => a.TargetTaskId is { } tid && overdueIds.Contains(tid)))
        {
            failures.Add("Expected plan to target at least one real overdue task ID");
        }

        if (checks.TryGetProperty("required_priority", out var requiredPriority)
            && actions.Any(a => a.Priority?.ToString() != requiredPriority.GetString()))
        {
            failures.Add($"Expected each action to set priority {requiredPriority.GetString()}.");
        }

        if (checks.TryGetProperty("required_title_groups", out var titleGroups))
        {
            foreach (var group in titleGroups.EnumerateArray())
            {
                var alternatives = group.EnumerateArray().Select(item => item.GetString()!).ToArray();
                if (!actions.Any(a => alternatives.Any(term =>
                    (a.Title ?? a.TargetTaskTitleSnapshot ?? string.Empty).Contains(term, StringComparison.OrdinalIgnoreCase))))
                {
                    failures.Add($"Expected a task title containing one of: {string.Join(", ", alternatives)}");
                }
            }
        }

        if (checks.TryGetProperty("target_task_keys", out var targets))
        {
            var allowedTargets = targets.EnumerateArray().Select(item => datasetIds[item.GetString()!]).ToHashSet();
            if (!actions.Any(a => a.TargetTaskId is { } id && allowedTargets.Contains(id))
                || actions.Any(a => a.TargetTaskId is { } id && !allowedTargets.Contains(id)))
            {
                failures.Add("Expected all targeted tasks to belong to the specified scenario.");
            }
        }

        if (checks.TryGetProperty("must_call_tools", out var mustToolsEl) && mustToolsEl.GetBoolean()
            && !result.Trace.Steps.Any(s => s.Kind == AgentTraceStepKind.ToolCall))
        {
            failures.Add("Expected at least one read-only tool call before generating plan");
        }

        return failures;
    }
}
