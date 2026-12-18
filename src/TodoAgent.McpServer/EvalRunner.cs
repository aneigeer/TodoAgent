using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using TodoAgent.Domain.Models;
using TodoAgent.Domain.Search;
using TodoAgent.Infrastructure.Persistence;
using TodoAgent.Infrastructure.Search;

namespace TodoAgent.McpServer;

/// <summary>
/// Headless C# harness for retrieval evaluation (<c>--eval-search</c>), scale benchmarks (<c>--benchmark-scale</c>),
/// and delegating agent evaluation (<c>--eval-agent</c>) to <see cref="AgentEvalRunner"/>.
/// </summary>
internal static class EvalRunner
{
    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false,
    };

    public static Task<int> RunAgentEvalAsync(
        string datasetPath, bool liveMode, string? baseUrl, string? model, CancellationToken cancellationToken) =>
        AgentEvalRunner.RunAsync(datasetPath, liveMode, baseUrl, model, cancellationToken);

    public static async Task<int> RunSearchEvalAsync(string datasetPath, CancellationToken cancellationToken)
    {
        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(datasetPath, cancellationToken).ConfigureAwait(false));
        var root = doc.RootElement;

        return await WithTempRepositoryAsync("eval-search", async repository =>
        {
            var idMap = await SeedTasksFromDatasetAsync(repository, root.GetProperty("tasks"), cancellationToken).ConfigureAwait(false);
            var reverseIdMap = idMap.ToDictionary(kv => kv.Value, kv => kv.Key);

            using var embeddingProvider = new ConfigurableEmbeddingProvider();
            await using var hybridSearch = new SqliteHybridSearchService(repository, embeddingProvider, TimeProvider.System);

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
                    var relevantKeys = new JsonArray(qEl.GetProperty("relevant_ids").EnumerateArray()
                        .Select(rel => (JsonNode?)(rel.GetString() ?? string.Empty)).ToArray());

                    var sw = Stopwatch.StartNew();
                    var hits = await hybridSearch.SearchAsync(query, mode, limit: 5, includeArchived: false, cancellationToken).ConfigureAwait(false);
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

                runsNode[key] = new JsonObject { ["label"] = label, ["results"] = queryResults };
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
        }, cancellationToken).ConfigureAwait(false);
    }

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
                var item = TodoItem.Create(
                    isNeedle ? "尾部检索校验任务：全量向量索引与组会检索" : $"工作任务 #{i:D5} - {topics[i % topics.Length]}",
                    now.AddMinutes(-i),
                    notes: isNeedle ? "用于核验全量索引覆盖尾部记录与中文二字词检索" : $"第 {i} 条压测数据备注，模块 mod-{i % 32}",
                    priority: (TodoPriority)(i % 4),
                    dueDate: today.AddDays((i % 30) - 5),
                    tags: [$"mod{i % 32}", isNeedle ? "needle" : "bench"]);
                if (isNeedle)
                {
                    needleId = item.Id;
                }

                await repository.AddAsync(item, cancellationToken).ConfigureAwait(false);
            }

            seedSw.Stop();

            await using var hybrid = new SqliteHybridSearchService(repository, new LocalHashEmbeddingProvider(), TimeProvider.System);
            var warmSw = Stopwatch.StartNew();
            var indexedCount = await hybrid.WarmIndexAsync(includeArchived: false, cancellationToken).ConfigureAwait(false);
            warmSw.Stop();

            var needleHits = await hybrid.SearchHybridAsync("尾部检索校验任务", limit: 5, cancellationToken: cancellationToken).ConfigureAwait(false);
            var needleFound = needleHits.Any(h => h.Task.Id == needleId);

            string[] benchQueries = ["组会", "报销", "SQLite WAL", "Kubernetes OOMKilled", "尾部检索校验任务", "OpenTelemetry 导出器"];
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

            var heapDeltaMb = Math.Round((GC.GetTotalMemory(forceFullCollection: true) - memBeforeBytes) / (1024.0 * 1024.0), 2);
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
                ["sqlite_db_size_mb"] = Math.Round(new FileInfo(tempDb).Length / (1024.0 * 1024.0), 2),
            };

            Console.WriteLine(report.ToJsonString(JsonOptions));
            return needleFound ? 0 : 1;
        }
        finally
        {
            CleanupTempDb(tempDb);
        }
    }

    internal static async Task<int> WithTempRepositoryAsync(
        string prefix, Func<SqliteTodoRepository, Task<int>> action, CancellationToken cancellationToken)
    {
        var tempDb = Path.Combine(Path.GetTempPath(), $"todoagent-{prefix}-{Guid.NewGuid():N}.db");
        try
        {
            using var repository = SqliteTodoRepository.FromDatabasePath(tempDb);
            await repository.InitializeAsync(cancellationToken).ConfigureAwait(false);
            return await action(repository).ConfigureAwait(false);
        }
        finally
        {
            CleanupTempDb(tempDb);
        }
    }

    internal static async Task<Dictionary<string, Guid>> SeedTasksFromDatasetAsync(
        SqliteTodoRepository repository, JsonElement tasksEl, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var idMap = new Dictionary<string, Guid>(StringComparer.Ordinal);

        foreach (var t in tasksEl.EnumerateArray())
        {
            var symId = t.GetProperty("id").GetString() ?? Guid.NewGuid().ToString("N");
            var title = t.GetProperty("title").GetString() ?? "Untitled";
            var notes = t.TryGetProperty("notes", out var nEl) ? nEl.GetString() ?? string.Empty : string.Empty;
            var priority = t.TryGetProperty("priority", out var pEl)
                && Enum.TryParse<TodoPriority>(pEl.GetString(), ignoreCase: true, out var parsedP)
                ? parsedP
                : TodoPriority.Medium;

            DateOnly? dueDate = t.TryGetProperty("due_offset_days", out var dueEl) && dueEl.TryGetInt32(out var offset)
                ? today.AddDays(offset)
                : null;

            var tags = t.TryGetProperty("tags", out var tagsEl) && tagsEl.ValueKind == JsonValueKind.Array
                ? tagsEl.EnumerateArray().Select(tag => tag.GetString()).Where(s => !string.IsNullOrWhiteSpace(s)).Cast<string>().ToList()
                : [];

            var item = TodoItem.Create(title, now, notes, priority, dueDate, tags);
            if (t.TryGetProperty("subtasks", out var subEl) && subEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var sub in subEl.EnumerateArray().Select(s => s.GetString()).Where(s => !string.IsNullOrWhiteSpace(s)))
                {
                    item.AddSubTask(sub!, now);
                }
            }

            await repository.AddAsync(item, cancellationToken).ConfigureAwait(false);
            idMap[symId] = item.Id;
        }

        return idMap;
    }

    private static double Percentile(List<double> values, double p)
    {
        if (values.Count == 0)
        {
            return 0;
        }

        var sorted = values.OrderBy(v => v).ToArray();
        var idx = (int)Math.Round((p / 100.0) * (sorted.Length - 1));
        return sorted[Math.Clamp(idx, 0, sorted.Length - 1)];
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
