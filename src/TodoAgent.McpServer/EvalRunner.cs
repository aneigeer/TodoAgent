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
using TodoAgent.Domain.Models;
using TodoAgent.Domain.Search;
using TodoAgent.Domain.Undo;
using TodoAgent.Infrastructure.Persistence;
using TodoAgent.Infrastructure.Search;

namespace TodoAgent.McpServer;

/// <summary>
/// Headless C# evaluation runner invoked by <c>evals/eval_search.py</c> and <c>evals/eval_agent.py</c>.
/// Executes the REAL compiled C# <see cref="SqliteHybridSearchService"/>, <see cref="ActionPlanValidator"/>,
/// <see cref="TaskPlanningAgent"/>, <see cref="MeetingTranscriptPlanner"/>, <see cref="AgentLoopRunner"/>,
/// and <see cref="OpenAiCompatibleLlmClient"/> against an isolated SQLite database — zero Python mocks
/// and zero hardcoded latencies or token counts.
/// </summary>
internal static class EvalRunner
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false,
    };

    public static async Task<int> RunSearchEvalAsync(string datasetPath, CancellationToken cancellationToken)
    {
        var raw = await File.ReadAllTextAsync(datasetPath, cancellationToken).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(raw);
        var root = doc.RootElement;

        var tempDb = Path.Combine(Path.GetTempPath(), $"todoagent-eval-search-{Guid.NewGuid():N}.db");
        try
        {
            using var repository = SqliteTodoRepository.FromDatabasePath(tempDb);
            await repository.InitializeAsync(cancellationToken).ConfigureAwait(false);

            var idMap = await SeedTasksFromDatasetAsync(repository, root.GetProperty("tasks"), cancellationToken)
                .ConfigureAwait(false);
            var reverseIdMap = idMap.ToDictionary(kv => kv.Value, kv => kv.Key);

            using var embeddingProvider = new ConfigurableEmbeddingProvider();
            var hybridSearch = new SqliteHybridSearchService(repository, embeddingProvider, TimeProvider.System);

            // Cold index build pass (measures real batch embedding + SQLite persistence latency).
            var coldSw = Stopwatch.StartNew();
            _ = await hybridSearch.SearchAsync("warmup", HybridSearchMode.Hybrid, limit: 5, includeArchived: false, cancellationToken)
                .ConfigureAwait(false);
            coldSw.Stop();

            var modes = new (string Key, string Label, HybridSearchMode Mode)[]
            {
                ("lexical_bm25", "C# SQLite FTS5 BM25", HybridSearchMode.LexicalOnly),
                ("vector_only", $"C# Vector ({embeddingProvider.ModelName})", HybridSearchMode.VectorOnly),
                ("hybrid_rrf", "C# Hybrid RRF + Rerank", HybridSearchMode.Hybrid),
            };

            var runsNode = new JsonObject();
            var queriesEl = root.GetProperty("search_queries");

            foreach (var (key, label, mode) in modes)
            {
                var queryResults = new JsonArray();
                foreach (var qEl in queriesEl.EnumerateArray())
                {
                    var query = qEl.GetProperty("query").GetString() ?? string.Empty;
                    var category = qEl.TryGetProperty("category", out var catEl) ? catEl.GetString() ?? "general" : "general";
                    var relevantKeys = new JsonArray();
                    foreach (var rel in qEl.GetProperty("relevant_ids").EnumerateArray())
                    {
                        relevantKeys.Add(rel.GetString() ?? string.Empty);
                    }

                    var sw = Stopwatch.StartNew();
                    var hits = await hybridSearch
                        .SearchAsync(query, mode, limit: 5, includeArchived: false, cancellationToken)
                        .ConfigureAwait(false);
                    sw.Stop();

                    var returnedKeys = new JsonArray();
                    foreach (var hit in hits)
                    {
                        if (reverseIdMap.TryGetValue(hit.Task.Id, out var dsId))
                        {
                            returnedKeys.Add(dsId);
                        }
                    }

                    queryResults.Add(new JsonObject
                    {
                        ["query"] = query,
                        ["category"] = category,
                        ["relevant_ids"] = relevantKeys,
                        ["returned_ids"] = returnedKeys,
                        ["latency_ms"] = Math.Round(sw.Elapsed.TotalMilliseconds, 4),
                    });
                }

                runsNode[key] = new JsonObject
                {
                    ["label"] = label,
                    ["results"] = queryResults,
                };
            }

            var output = new JsonObject
            {
                ["engine"] = "C# SqliteHybridSearchService",
                ["embedding_model"] = embeddingProvider.ModelName,
                ["task_count"] = idMap.Count,
                ["query_count"] = queriesEl.GetArrayLength(),
                ["cold_index_ms"] = Math.Round(coldSw.Elapsed.TotalMilliseconds, 3),
                ["runs"] = runsNode,
            };

            Console.WriteLine(output.ToJsonString(JsonOptions));
            return 0;
        }
        finally
        {
            CleanupTempDb(tempDb);
        }
    }

    public static async Task<int> RunAgentEvalAsync(
        string datasetPath,
        bool liveMode,
        string? baseUrl,
        string? model,
        CancellationToken cancellationToken)
    {
        var raw = await File.ReadAllTextAsync(datasetPath, cancellationToken).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(raw);
        var root = doc.RootElement;

        var tempDb = Path.Combine(Path.GetTempPath(), $"todoagent-eval-agent-{Guid.NewGuid():N}.db");
        using var telemetry = new AgentTelemetryExporter();
        try
        {
            using var repository = SqliteTodoRepository.FromDatabasePath(tempDb);
            await repository.InitializeAsync(cancellationToken).ConfigureAwait(false);

            var idMap = await SeedTasksFromDatasetAsync(repository, root.GetProperty("tasks"), cancellationToken)
                .ConfigureAwait(false);

            var validator = new ActionPlanValidator(repository, timeProvider: TimeProvider.System);

            // Part A: Execute REAL C# ActionPlanValidator on all guardrail cases.
            var guardrailResults = new JsonArray();
            foreach (var gc in root.GetProperty("guardrail_cases").EnumerateArray())
            {
                var name = gc.GetProperty("name").GetString() ?? "unnamed";
                var expectedValid = gc.GetProperty("expected_valid").GetBoolean();
                var createOnly = gc.TryGetProperty("create_only", out var coEl) && coEl.GetBoolean();
                var rawPlanJson = gc.GetProperty("plan_json").GetRawText();

                // Substitute symbolic dataset IDs (e.g. "{{t01}}") with real SQLite task GUIDs.
                foreach (var (symId, realGuid) in idMap)
                {
                    rawPlanJson = rawPlanJson.Replace("{{" + symId + "}}", realGuid.ToString("D"), StringComparison.Ordinal);
                }

                var sw = Stopwatch.StartNew();
                var val = await validator.ValidateAsync(rawPlanJson, cancellationToken).ConfigureAwait(false);
                var errors = new List<string>(val.Errors);
                if (val.IsValid && val.Plan is not null && createOnly)
                {
                    foreach (var action in val.Plan.Actions)
                    {
                        if (action.Type != ProposedActionType.Create)
                        {
                            errors.Add($"Create-only guardrail rejected action type '{action.Type}'.");
                        }
                    }
                }

                sw.Stop();
                var actualValid = val.IsValid && errors.Count == 0;
                var errsJson = new JsonArray();
                foreach (var e in errors) errsJson.Add(e);

                guardrailResults.Add(new JsonObject
                {
                    ["name"] = name,
                    ["expected_valid"] = expectedValid,
                    ["actual_valid"] = actualValid,
                    ["passed"] = actualValid == expectedValid,
                    ["latency_ms"] = Math.Round(sw.Elapsed.TotalMilliseconds, 4),
                    ["errors"] = errsJson,
                });
            }

            // Part B: Execute REAL C# TaskPlanningAgent + AgentLoopRunner (+ ApplyPlan + Undo).
            using var embeddingProvider = new ConfigurableEmbeddingProvider();
            var hybridSearch = new SqliteHybridSearchService(repository, embeddingProvider, TimeProvider.System);
            var readTools = new TodoReadTools(repository, TimeProvider.System, hybridSearch);
            var undoService = new UndoService(repository, historyStore: repository);

            HttpClient? liveHttpClient = null;
            ILlmClient llmClient;
            string executionMode;

            if (liveMode)
            {
                var apiKey = Environment.GetEnvironmentVariable("TODOAGENT_API_KEY")?.Trim()
                    ?? Environment.GetEnvironmentVariable("OPENAI_API_KEY")?.Trim()
                    ?? string.Empty;
                if (string.IsNullOrWhiteSpace(apiKey))
                {
                    Console.Error.WriteLine("TODOAGENT_API_KEY is required for --live agent eval.");
                    return 2;
                }

                var resolvedBaseUrl = string.IsNullOrWhiteSpace(baseUrl)
                    ? Environment.GetEnvironmentVariable("TODOAGENT_BASE_URL")?.Trim() ?? "https://api.deepseek.com/v1"
                    : baseUrl.Trim();
                var resolvedModel = string.IsNullOrWhiteSpace(model)
                    ? Environment.GetEnvironmentVariable("TODOAGENT_MODEL")?.Trim() ?? "deepseek-flash"
                    : model.Trim();

                liveHttpClient = new HttpClient(new SocketsHttpHandler
                {
                    PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                });
                llmClient = new OpenAiCompatibleLlmClient(
                    liveHttpClient,
                    new LlmClientOptions(resolvedBaseUrl, resolvedModel, apiKey, TimeoutSeconds: 60, MaxTransientRetries: 2));
                executionMode = "live-api";
            }
            else
            {
                llmClient = new DemoLlmClient();
                executionMode = "offline-demo";
            }

            var agentRuns = new JsonArray();
            try
            {
                var planner = new TaskPlanningAgent(
                    llmClient,
                    readTools,
                    validator,
                    TimeProvider.System,
                    new TaskPlanningAgentOptions(MaxToolRounds: 4, MaxValidationRetries: 2, MaxTotalDuration: TimeSpan.FromSeconds(120)),
                    readRepository: repository);

                var e2ePrompts = root.GetProperty("e2e_scenarios");
                foreach (var sc in e2ePrompts.EnumerateArray())
                {
                    var name = sc.GetProperty("name").GetString() ?? "scenario";
                    var kind = sc.GetProperty("kind").GetString() ?? "planning";
                    var prompt = sc.GetProperty("prompt").GetString() ?? string.Empty;

                    AgentRunResult runResult;
                    var sw = Stopwatch.StartNew();
                    if (string.Equals(kind, "meeting", StringComparison.OrdinalIgnoreCase))
                    {
                        runResult = await planner
                            .PlanMeetingTranscriptAsync(prompt, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        runResult = await planner.PlanAsync(prompt, cancellationToken).ConfigureAwait(false);
                    }

                    var applyAndUndoSucceeded = false;
                    if (runResult.Succeeded && runResult.Plan is not null && runResult.Plan.Actions.Count > 0)
                    {
                        var applied = await repository
                            .ApplyPlanAsync(runResult.Plan, selectedActionIds: null, DateTimeOffset.UtcNow, cancellationToken)
                            .ConfigureAwait(false);
                        undoService.Push(applied.UndoBatch);
                        var undone = await undoService.UndoLatestAsync(cancellationToken).ConfigureAwait(false);
                        applyAndUndoSucceeded = undone is not null;
                    }
                    else if (runResult.Succeeded)
                    {
                        applyAndUndoSucceeded = true;
                    }

                    sw.Stop();
                    var toolCalls = runResult.Trace.Steps.Count(s => s.Kind == AgentTraceStepKind.ToolCall);

                    agentRuns.Add(new JsonObject
                    {
                        ["name"] = name,
                        ["kind"] = kind,
                        ["succeeded"] = runResult.Succeeded,
                        ["apply_and_undo_ok"] = applyAndUndoSucceeded,
                        ["action_count"] = runResult.Plan?.Actions.Count ?? 0,
                        ["tool_calls"] = toolCalls,
                        ["retries"] = runResult.Trace.RetryCount,
                        ["latency_ms"] = runResult.Trace.TotalDurationMs,
                        ["wall_ms"] = Math.Round(sw.Elapsed.TotalMilliseconds, 2),
                        ["prompt_tokens"] = runResult.Trace.EstimatedPromptTokens,
                        ["completion_tokens"] = runResult.Trace.EstimatedCompletionTokens,
                        ["tokens_are_estimated"] = runResult.Trace.TokensAreEstimated,
                        ["model"] = runResult.Trace.ModelName,
                        ["error"] = runResult.ErrorMessage,
                    });
                }
            }
            finally
            {
                liveHttpClient?.Dispose();
            }

            var output = new JsonObject
            {
                ["engine"] = "C# TaskPlanningAgent + ActionPlanValidator + AgentLoopRunner",
                ["execution_mode"] = executionMode,
                ["model"] = llmClient.ModelName,
                ["otel_spans_recorded"] = telemetry.RecentSpans.Count,
                ["otel_metrics_recorded"] = telemetry.RecentMetrics.Count,
                ["guardrail_results"] = guardrailResults,
                ["e2e_runs"] = agentRuns,
            };

            Console.WriteLine(output.ToJsonString(JsonOptions));
            return 0;
        }
        finally
        {
            CleanupTempDb(tempDb);
        }
    }

    private static async Task<Dictionary<string, Guid>> SeedTasksFromDatasetAsync(
        SqliteTodoRepository repository,
        JsonElement tasksEl,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var idMap = new Dictionary<string, Guid>(StringComparer.Ordinal);

        foreach (var t in tasksEl.EnumerateArray())
        {
            var symId = t.GetProperty("id").GetString() ?? Guid.NewGuid().ToString("N");
            var title = t.GetProperty("title").GetString() ?? "Untitled";
            var notes = t.TryGetProperty("notes", out var nEl) ? nEl.GetString() ?? string.Empty : string.Empty;
            var priorityStr = t.TryGetProperty("priority", out var pEl) ? pEl.GetString() ?? "Medium" : "Medium";
            var priority = Enum.TryParse<TodoPriority>(priorityStr, ignoreCase: true, out var parsedP)
                ? parsedP
                : TodoPriority.Medium;

            DateOnly? dueDate = null;
            if (t.TryGetProperty("due_offset_days", out var dueEl) && dueEl.TryGetInt32(out var offset))
            {
                dueDate = today.AddDays(offset);
            }

            var tags = new List<string>();
            if (t.TryGetProperty("tags", out var tagsEl) && tagsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var tag in tagsEl.EnumerateArray())
                {
                    var s = tag.GetString();
                    if (!string.IsNullOrWhiteSpace(s))
                    {
                        tags.Add(s);
                    }
                }
            }

            var item = TodoItem.Create(title, now, notes, priority, dueDate, tags);
            if (t.TryGetProperty("subtasks", out var subEl) && subEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var sub in subEl.EnumerateArray())
                {
                    var st = sub.GetString();
                    if (!string.IsNullOrWhiteSpace(st))
                    {
                        item.AddSubTask(st, now);
                    }
                }
            }

            await repository.AddAsync(item, cancellationToken).ConfigureAwait(false);
            idMap[symId] = item.Id;
        }

        return idMap;
    }

    private static void CleanupTempDb(string dbPath)
    {
        foreach (var suffix in new[] { string.Empty, "-wal", "-shm" })
        {
            var file = dbPath + suffix;
            if (File.Exists(file))
            {
                try { File.Delete(file); } catch { /* best-effort */ }
            }
        }
    }
}
