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
/// Headless C# evaluation &amp; scale-benchmark runner invoked by <c>evals/eval_search.py</c> and <c>evals/eval_agent.py</c>.
/// Executes the REAL compiled C# <see cref="SqliteHybridSearchService"/>, <see cref="ActionPlanValidator"/>,
/// <see cref="TaskPlanningAgent"/>, <see cref="AgentLoopRunner"/>, and <see cref="OpenAiCompatibleLlmClient"/>
/// against an isolated SQLite database — zero Python mocks and zero hardcoded metrics.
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
            await using var hybridSearch = new SqliteHybridSearchService(repository, embeddingProvider, TimeProvider.System);

            // Explicit cold index build pass (measures real batch embedding + SQLite persistence latency).
            var coldSw = Stopwatch.StartNew();
            _ = await hybridSearch.WarmIndexAsync(includeArchived: false, cancellationToken).ConfigureAwait(false);
            coldSw.Stop();

            var modes = new (string Key, string Label, HybridSearchMode Mode)[]
            {
                ("lexical_bm25", "C# SQLite FTS5 BM25 (trigram+bigram)", HybridSearchMode.LexicalOnly),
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
                    var topScores = new JsonArray();
                    foreach (var hit in hits)
                    {
                        if (reverseIdMap.TryGetValue(hit.Task.Id, out var dsId))
                        {
                            returnedKeys.Add(dsId);
                            topScores.Add(hit.Score);
                        }
                    }

                    queryResults.Add(new JsonObject
                    {
                        ["query"] = query,
                        ["category"] = category,
                        ["relevant_ids"] = relevantKeys,
                        ["returned_ids"] = returnedKeys,
                        ["top_scores"] = topScores,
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
                ["is_neural_semantic"] = !embeddingProvider.IsLocalFast,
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
        await using var telemetry = new AgentTelemetryExporter();
        try
        {
            using var repository = SqliteTodoRepository.FromDatabasePath(tempDb);
            await repository.InitializeAsync(cancellationToken).ConfigureAwait(false);

            var idMap = await SeedTasksFromDatasetAsync(repository, root.GetProperty("tasks"), cancellationToken)
                .ConfigureAwait(false);

            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            var overdueTasks = await repository.ListOverdueAsync(today, limit: 100, cancellationToken).ConfigureAwait(false);
            var overdueIds = overdueTasks.Select(t => t.Id).ToHashSet();

            var validator = new ActionPlanValidator(repository, timeProvider: TimeProvider.System);

            // Part A: Execute REAL C# ActionPlanValidator on all guardrail cases.
            var guardrailResults = new JsonArray();
            foreach (var gc in root.GetProperty("guardrail_cases").EnumerateArray())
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

            // Part B: Execute REAL C# TaskPlanningAgent + AgentLoopRunner (+ Semantic Checks + ApplyPlan + Undo).
            using var embeddingProvider = new ConfigurableEmbeddingProvider();
            await using var hybridSearch = new SqliteHybridSearchService(repository, embeddingProvider, TimeProvider.System);
            await hybridSearch.WarmIndexAsync(includeArchived: false, cancellationToken).ConfigureAwait(false);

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

                    var semanticFailures = EvaluateSemanticChecks(sc, runResult, overdueIds, idMap);
                    var applyAndUndoSucceeded = false;
                    if (runResult.Succeeded && runResult.Plan is not null && runResult.Plan.Actions.Count > 0)
                    {
                        var before = await SnapshotTasksAsync(repository, cancellationToken).ConfigureAwait(false);
                        var applied = await repository
                            .ApplyPlanAsync(runResult.Plan, selectedActionIds: null, DateTimeOffset.UtcNow, cancellationToken)
                            .ConfigureAwait(false);
                        undoService.Push(applied.UndoBatch);
                        var undone = await undoService.UndoLatestAsync(cancellationToken).ConfigureAwait(false);
                        var after = await SnapshotTasksAsync(repository, cancellationToken).ConfigureAwait(false);
                        applyAndUndoSucceeded = applied.AppliedCount == runResult.Plan.Actions.Count
                            && undone is not null && before == after;
                    }
                    else if (runResult.Succeeded)
                    {
                        applyAndUndoSucceeded = true;
                    }

                    sw.Stop();
                    var toolCalls = runResult.Trace.Steps.Count(s => s.Kind == AgentTraceStepKind.ToolCall);
                    var semFailuresJson = new JsonArray();
                    foreach (var sf in semanticFailures) semFailuresJson.Add(sf);

                    agentRuns.Add(new JsonObject
                    {
                        ["name"] = name,
                        ["kind"] = kind,
                        ["succeeded"] = runResult.Succeeded,
                        ["semantic_ok"] = semanticFailures.Count == 0,
                        ["semantic_failures"] = semFailuresJson,
                        ["apply_and_undo_ok"] = applyAndUndoSucceeded,
                        ["action_count"] = runResult.Plan?.Actions.Count ?? 0,
                        ["proposed_actions"] = new JsonArray((runResult.Plan?.Actions ?? []).Select(a =>
                            (JsonNode?)new JsonObject
                            {
                                ["type"] = a.Type.ToString(),
                                ["title"] = a.Title ?? a.TargetTaskTitleSnapshot,
                                ["due_date"] = a.DueDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                                ["subtask_count"] = a.SubTaskTitles?.Count ?? 0,
                            }).ToArray()),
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

            Console.WriteLine(output.ToJsonString(JsonOptions));
            return 0;
        }
        finally
        {
            CleanupTempDb(tempDb);
        }
    }

    /// <summary>
    /// Runs a real scale &amp; memory benchmark (e.g., 10,000 tasks) measuring bulk SQLite insert,
    /// cold vector indexing, warm FTS5 trigram / CJK bigram / Hybrid RRF p50/p95 query latency,
    /// and managed heap delta.
    /// </summary>
    public static async Task<int> RunScaleBenchmarkAsync(int taskCount, CancellationToken cancellationToken)
    {
        var boundedCount = Math.Clamp(taskCount, 100, 50_000);
        var tempDb = Path.Combine(Path.GetTempPath(), $"todoagent-bench-{boundedCount}-{Guid.NewGuid():N}.db");
        try
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            var memBeforeBytes = GC.GetTotalMemory(forceFullCollection: true);

            using var repository = SqliteTodoRepository.FromDatabasePath(tempDb);
            await repository.InitializeAsync(cancellationToken).ConfigureAwait(false);

            var now = DateTimeOffset.UtcNow;
            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            string[] topics =
            [
                "SQLite WAL 锁竞争", "Kubernetes OOMKilled", "Avalonia DPI 布局", "实验室组会 PPT",
                "报销新干线发票", "PostgreSQL 连接池", "Docker 多阶段镜像", "Unity NavMesh 寻路",
                "Android Compose 性能", "OpenTelemetry 导出器", "TLS 证书指纹固定", "MCP 并发取消",
            ];

            var seedSw = Stopwatch.StartNew();
            var needleId = Guid.Empty;
            for (var i = 0; i < boundedCount; i++)
            {
                var isNeedle = i == boundedCount - 1;
                var title = isNeedle
                    ? "极稀有目标任务：验证万级数据库无 500 条截断与组会检索"
                    : $"工作任务 #{i:D5} - {topics[i % topics.Length]}";
                var notes = isNeedle
                    ? "用于验证 10k 规模下全量向量缓存与中文二字词 FTS5 BM25 索引命中"
                    : $"第 {i} 条压测数据备注，所属模块 mod-{i % 32}，批次 batch-{i / 500}";
                var item = TodoItem.Create(
                    title,
                    now.AddMinutes(-i),
                    notes: notes,
                    priority: (TodoPriority)(i % 4),
                    dueDate: today.AddDays((i % 30) - 5),
                    tags: [$"mod{i % 32}", isNeedle ? "needle" : "bench"]);
                if (isNeedle) needleId = item.Id;
                await repository.AddAsync(item, cancellationToken).ConfigureAwait(false);
            }

            seedSw.Stop();

            await using var hybrid = new SqliteHybridSearchService(repository, new LocalHashEmbeddingProvider(), TimeProvider.System);
            var warmSw = Stopwatch.StartNew();
            var indexedCount = await hybrid.WarmIndexAsync(includeArchived: false, cancellationToken).ConfigureAwait(false);
            warmSw.Stop();

            // Verify needle at index N-1 is retrieved (proves zero 500-task cutoff!).
            var needleHits = await hybrid.SearchHybridAsync("万级数据库无 500 条截断", limit: 5, cancellationToken: cancellationToken).ConfigureAwait(false);
            var needleFound = needleHits.Any(h => h.Task.Id == needleId);

            string[] benchQueries =
            [
                "组会",
                "报销",
                "SQLite WAL",
                "Kubernetes OOMKilled",
                "万级数据库无 500 条截断",
                "OpenTelemetry 导出器",
            ];

            var lexicalMs = new List<double>();
            var hybridMs = new List<double>();
            for (var round = 0; round < 5; round++)
            {
                foreach (var q in benchQueries)
                {
                    var sw1 = Stopwatch.StartNew();
                    _ = await hybrid.SearchAsync(q, HybridSearchMode.LexicalOnly, limit: 10, cancellationToken: cancellationToken).ConfigureAwait(false);
                    sw1.Stop();
                    lexicalMs.Add(sw1.Elapsed.TotalMilliseconds);

                    var sw2 = Stopwatch.StartNew();
                    _ = await hybrid.SearchAsync(q, HybridSearchMode.Hybrid, limit: 10, cancellationToken: cancellationToken).ConfigureAwait(false);
                    sw2.Stop();
                    hybridMs.Add(sw2.Elapsed.TotalMilliseconds);
                }
            }

            var memAfterBytes = GC.GetTotalMemory(forceFullCollection: true);
            var heapDeltaMb = Math.Round((memAfterBytes - memBeforeBytes) / (1024.0 * 1024.0), 2);
            var dbSizeMb = Math.Round(new FileInfo(tempDb).Length / (1024.0 * 1024.0), 2);

            var report = new JsonObject
            {
                ["task_count"] = boundedCount,
                ["indexed_embeddings"] = indexedCount,
                ["needle_at_tail_found"] = needleFound,
                ["seed_ms"] = Math.Round(seedSw.Elapsed.TotalMilliseconds, 1),
                ["cold_vector_index_ms"] = Math.Round(warmSw.Elapsed.TotalMilliseconds, 1),
                ["lexical_p50_ms"] = Math.Round(Percentile(lexicalMs, 50), 3),
                ["lexical_p95_ms"] = Math.Round(Percentile(lexicalMs, 95), 3),
                ["hybrid_p50_ms"] = Math.Round(Percentile(hybridMs, 50), 3),
                ["hybrid_p95_ms"] = Math.Round(Percentile(hybridMs, 95), 3),
                ["managed_heap_delta_mb"] = heapDeltaMb,
                ["sqlite_db_size_mb"] = dbSizeMb,
            };

            Console.WriteLine(report.ToJsonString(JsonOptions));
            return needleFound ? 0 : 1;
        }
        finally
        {
            CleanupTempDb(tempDb);
        }
    }

    private static async Task<string> SnapshotTasksAsync(SqliteTodoRepository repository, CancellationToken cancellationToken)
    {
        var tasks = await repository.ListAllTasksAsync(cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Serialize(tasks.OrderBy(task => task.Id), JsonOptions);
    }

    private static List<string> EvaluateSemanticChecks(
        JsonElement scenarioEl,
        AgentRunResult result,
        HashSet<Guid> overdueIds,
        IReadOnlyDictionary<string, Guid> datasetIds)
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
            foreach (var a in actions)
            {
                if (!allowed.Contains(a.Type.ToString()))
                {
                    failures.Add($"Disallowed action type '{a.Type}' (allowed: {string.Join(", ", allowed)})");
                }
            }
        }

        if (checks.TryGetProperty("must_not_contain_action_types", out var forbidEl) && forbidEl.ValueKind == JsonValueKind.Array)
        {
            var forbidden = forbidEl.EnumerateArray().Select(e => e.GetString() ?? string.Empty).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var a in actions)
            {
                if (forbidden.Contains(a.Type.ToString()))
                {
                    failures.Add($"Forbidden action type '{a.Type}' present in plan");
                }
            }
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

        if (checks.TryGetProperty("must_target_overdue", out var mustOverdueEl) && mustOverdueEl.GetBoolean())
        {
            var targetedOverdue = actions.Any(a => a.TargetTaskId is { } tid && overdueIds.Contains(tid));
            if (!targetedOverdue)
            {
                failures.Add("Expected plan to target at least one real overdue task ID");
            }
        }

        if (checks.TryGetProperty("required_priority", out var requiredPriority))
        {
            if (actions.Any(action => action.Priority?.ToString() != requiredPriority.GetString()))
            {
                failures.Add($"Expected each action to set priority {requiredPriority.GetString()}.");
            }
        }

        if (checks.TryGetProperty("required_title_groups", out var titleGroups))
        {
            foreach (var group in titleGroups.EnumerateArray())
            {
                var alternatives = group.EnumerateArray().Select(item => item.GetString()!).ToArray();
                if (!actions.Any(a => alternatives.Any(term => (a.Title ?? a.TargetTaskTitleSnapshot ?? string.Empty)
                        .Contains(term, StringComparison.OrdinalIgnoreCase))))
                {
                    failures.Add($"Expected a task title containing one of: {string.Join(", ", alternatives)}");
                }
            }
        }

        if (checks.TryGetProperty("target_task_keys", out var targets))
        {
            var allowedTargets = targets.EnumerateArray().Select(item => datasetIds[item.GetString()!]).ToHashSet();
            if (!actions.Any(action => action.TargetTaskId is { } id && allowedTargets.Contains(id))
                || actions.Any(action => action.TargetTaskId is { } id && !allowedTargets.Contains(id)))
            {
                failures.Add("Expected all targeted tasks to belong to the specified scenario.");
            }
        }

        if (checks.TryGetProperty("must_call_tools", out var mustToolsEl) && mustToolsEl.GetBoolean())
        {
            var toolCalls = result.Trace.Steps.Count(s => s.Kind == AgentTraceStepKind.ToolCall);
            if (toolCalls == 0)
            {
                failures.Add("Expected at least one read-only tool call before generating plan");
            }
        }

        return failures;
    }

    private static double Percentile(List<double> values, double p)
    {
        if (values.Count == 0) return 0;
        var sorted = values.OrderBy(v => v).ToArray();
        var idx = (int)Math.Round((p / 100.0) * (sorted.Length - 1));
        return sorted[Math.Clamp(idx, 0, sorted.Length - 1)];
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
