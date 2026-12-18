using System.Net;
using System.Text;
using System.Text.Json;
using TodoAgent.Agent.Llm;
using TodoAgent.Agent.Observability;
using TodoAgent.Agent.Orchestration;
using TodoAgent.Agent.Tools;
using TodoAgent.Agent.Validation;
using TodoAgent.Domain.Abstractions;
using TodoAgent.Domain.Models;
using TodoAgent.Domain.Search;
using TodoAgent.Domain.Team;
using TodoAgent.Infrastructure.Persistence;
using TodoAgent.Infrastructure.Search;
using TodoAgent.Infrastructure.Sync;
using TodoAgent.McpServer;

namespace TodoAgent.Tests.Infrastructure;

public sealed class ProductionHardeningTests
{
    [Fact]
    public async Task OpenAiCompatibleEmbeddingProvider_BatchesRequests_HandlesOutOfOrderIndex_AndRetries503()
    {
        var callCount = 0;
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            callCount++;
            if (callCount == 1)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                {
                    Content = new StringContent("temporary overload"),
                });
            }

            // Return vectors intentionally out of index order to verify index alignment.
            const string json = """
                {
                  "data": [
                    { "index": 1, "embedding": [0.0, 3.0, 4.0] },
                    { "index": 0, "embedding": [3.0, 4.0, 0.0] }
                  ]
                }
                """;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            });
        });

        using var httpClient = new HttpClient(handler);
        var provider = new OpenAiCompatibleEmbeddingProvider(
            httpClient,
            baseUrl: "https://example.invalid/v1",
            modelName: "text-embedding-3-small",
            apiKey: "test-key",
            dimensions: 3);

        var vectors = await provider.EmbedBatchAsync(["alpha", "beta"]);

        Assert.Equal(2, callCount); // 1 failed + 1 batched retry (NOT N+1 serial calls)
        Assert.Equal(2, vectors.Count);
        Assert.InRange(vectors[0][0], 0.59f, 0.61f); // 3/5 normalized
        Assert.InRange(vectors[1][1], 0.59f, 0.61f); // 3/5 normalized
    }

    [Fact]
    public async Task SqliteHybridSearchService_CoexistsMultipleModels_AndDegradesGracefullyOnVectorFailure()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"todoagent-v4-emb-{Guid.NewGuid():N}.db");
        try
        {
            using var repo = SqliteTodoRepository.FromDatabasePath(dbPath);
            await repo.InitializeAsync();
            var now = DateTimeOffset.UtcNow;

            var task = TodoItem.Create("Refactor SQLite composite embedding key", now, notes: "multi-model test");
            await repo.AddAsync(task);

            // Populate two different embedding models for the exact same task_id.
            using var hashService = new SqliteHybridSearchService(repo, new LocalHashEmbeddingProvider());
            await hashService.WarmIndexAsync();
            var hashHits = await hashService.SearchHybridAsync("composite embedding");
            Assert.Contains(hashHits, h => h.Task.Id == task.Id);

            var secondModel = new ConstantEmbeddingProvider("custom-model-v2", [1f, 0f, 0f, 0f]);
            using var secondService = new SqliteHybridSearchService(repo, secondModel);
            await secondService.WarmIndexAsync();
            var secondHits = await secondService.SearchHybridAsync("composite embedding");
            Assert.Contains(secondHits, h => h.Task.Id == task.Id);

            // Both models must coexist in SQLite without clobbering each other (Schema v4 composite PK).
            var firstCache = await repo.LoadTaskEmbeddingsAsync("local-ngram-hash-256");
            var secondCache = await repo.LoadTaskEmbeddingsAsync("custom-model-v2");
            Assert.True(firstCache.ContainsKey(task.Id));
            Assert.True(secondCache.ContainsKey(task.Id));

            // Failing remote embedding provider degrades gracefully to BM25 results instead of throwing.
            using var failingService = new SqliteHybridSearchService(repo, new ThrowingEmbeddingProvider());
            var degradedHits = await failingService.SearchHybridAsync("composite embedding");
            Assert.Contains(degradedHits, h => h.Task.Id == task.Id);
            Assert.All(degradedHits, h => Assert.Equal("lexical-bm25", h.MatchReason));
        }
        finally
        {
            CleanupDb(dbPath);
        }
    }

    [Fact]
    public async Task AgentTelemetryExporter_RecordsRealNonNullActivitiesAndMetricsToJsonl()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"todoagent-otel-{Guid.NewGuid():N}");
        try
        {
            string jsonlPath;
            await using (var exporter = new AgentTelemetryExporter(jsonlDirectory: tempDir))
            {
                using (var activity = AgentTelemetry.ActivitySource.StartActivity("agent.test.span"))
                {
                    Assert.NotNull(activity);
                    activity!.SetTag("test.key", "ok");
                }

                AgentTelemetry.LlmRequestsTotal.Add(1, new KeyValuePair<string, object?>("model", "unit-test"));
                await exporter.FlushAsync();

                Assert.Contains(exporter.RecentSpans, s => s.Name == "agent.test.span");
                Assert.Contains(exporter.RecentMetrics, m => m.InstrumentName == "todoagent.llm.requests");
                Assert.NotNull(exporter.JsonlFilePath);
                jsonlPath = exporter.JsonlFilePath!;
            }

            Assert.True(File.Exists(jsonlPath));
            var lines = File.ReadAllLines(jsonlPath);
            Assert.True(lines.Length >= 2);
            foreach (var line in lines)
            {
                using var doc = JsonDocument.Parse(line);
                Assert.Equal(AgentTelemetry.SourceName, doc.RootElement.GetProperty("service").GetString());
            }
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task LanTeamSyncHost_PersistedTlsCert_PreservesFingerprintAcrossRestarts()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"todoagent-cert-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var certPath = Path.Combine(tempDir, "lan-sync-cert.pfx");
        var dbPath = Path.Combine(tempDir, "leader.db");

        try
        {
            using var repo = new SqliteTodoRepository(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Pooling = false,
            }.ToString());
            await repo.InitializeAsync();
            await repo.UpsertTeamMemberAsync(TeamMember.Create("Leader", TeamRole.Leader, DateTimeOffset.UtcNow));

            string firstFingerprint;
            await using (var host1 = new LanTeamSyncHost(repo, certificatePath: certPath))
            {
                await host1.StartAsync(0, "123456");
                firstFingerprint = host1.CertificateFingerprint;
                Assert.True(TodoAgent.Infrastructure.Settings.LocalSecretProtector.IsProtectedValue(await File.ReadAllTextAsync(certPath)));
                Assert.Equal(64, firstFingerprint.Length);
                await host1.StopAsync();
            }

            await using var host2 = new LanTeamSyncHost(repo, certificatePath: certPath);
            await host2.StartAsync(0, "123456");
            Assert.Equal(firstFingerprint, host2.CertificateFingerprint);
            await host2.StopAsync();
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void AgentLoopRunner_TrimContextWindow_NeverOrphansToolMessagesAndCountsToolCallArgs()
    {
        var bigArgs = new string('x', 800);
        var messages = new List<LlmMessage>
        {
            new(LlmRole.System, "sys"),
            new(LlmRole.User, "initial prompt"),
            new(LlmRole.Assistant, null, [new LlmToolCall("call_1", "search_tasks", bigArgs), new LlmToolCall("call_2", "list_overdue_tasks", "{}")]),
            new(LlmRole.Tool, "result_1", ToolCallId: "call_1", ToolName: "search_tasks"),
            new(LlmRole.Tool, "result_2", ToolCallId: "call_2", ToolName: "list_overdue_tasks"),
            new(LlmRole.Assistant, null, [new LlmToolCall("call_3", "get_workload_summary", "{}")]),
            new(LlmRole.Tool, "result_3", ToolCallId: "call_3", ToolName: "get_workload_summary"),
        };

        var measured = AgentLoopRunner.MeasureMessageChars(messages[2]);
        Assert.True(measured >= 800, "ToolCalls arguments must be counted toward context budget.");

        var removed = AgentLoopRunner.TrimContextWindowIfNeeded(messages, maxContextChars: 400);

        // Must have evicted the entire first atomic tool group (Assistant + 2 Tools = 3 messages).
        Assert.Equal(3, removed);
        Assert.Equal(4, messages.Count);
        Assert.Equal(LlmRole.System, messages[0].Role);
        Assert.Equal(LlmRole.User, messages[1].Role);
        Assert.Equal(LlmRole.Assistant, messages[2].Role);
        Assert.Equal("call_3", messages[2].ToolCalls![0].Id);
        Assert.Equal(LlmRole.Tool, messages[3].Role);
        Assert.Equal("call_3", messages[3].ToolCallId);
    }

    [Fact]
    public async Task OpenAiCompatibleLlmClient_RetriesSingleAttemptTimeout_AndFallsBackStreamOptions_AndStreamsToolCalls()
    {
        // 1. Timeout retry + stream_options 400 fallback + SSE streaming tool_calls assembly.
        var attempts = 0;
        var sawRequestWithoutStreamOptions = false;
        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            attempts++;
            var body = await req.Content!.ReadAsStringAsync(ct);

            if (attempts == 1)
            {
                // Simulate per-attempt timeout (TaskCanceledException while caller token isn't cancelled).
                throw new TaskCanceledException("Simulated single-attempt timeout");
            }

            if (attempts == 2)
            {
                Assert.Contains("stream_options", body);
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("""{"error":"unknown parameter: stream_options"}"""),
                };
            }

            sawRequestWithoutStreamOptions = !body.Contains("stream_options", StringComparison.Ordinal);
            const string sse =
                "data: {\"model\":\"deepseek-flash\",\"choices\":[{\"delta\":{\"reasoning_content\":\"think...\",\"tool_calls\":[{\"index\":0,\"id\":\"call_abc\",\"function\":{\"name\":\"search_\",\"arguments\":\"{\\\"query\\\":\\\"\"}}]}}]}\n\n" +
                "data: {\"model\":\"deepseek-flash\",\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"name\":\"tasks\",\"arguments\":\"SQLite\\\"}\"}}]},\"finish_reason\":\"tool_calls\"}]}\n\n" +
                "data: [DONE]\n\n";

            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
            };
            return resp;
        });

        using var httpClient = new HttpClient(handler);
        var client = new OpenAiCompatibleLlmClient(
            httpClient,
            new LlmClientOptions("https://example.invalid/v1", "deepseek-flash", "k", TimeoutSeconds: 5, MaxTransientRetries: 2),
            delayAsync: (_, _) => Task.CompletedTask);

        var streamedChunks = new List<string>();
        var request = new LlmCompletionRequest(
            Messages: [new LlmMessage(LlmRole.User, "find sqlite")],
            Tools: [new LlmToolDefinition("search_tasks", "search", "{\"type\":\"object\"}")],
            OnStreamChunk: new SynchronousProgress(s => streamedChunks.Add(s)));

        var result = await client.CompleteAsync(request);

        Assert.Equal(3, attempts);
        Assert.True(sawRequestWithoutStreamOptions);
        Assert.Equal("think...", result.ReasoningContent);
        Assert.Single(result.ToolCalls);
        Assert.Equal("call_abc", result.ToolCalls[0].Id);
        Assert.Equal("search_tasks", result.ToolCalls[0].Name);
        Assert.Equal("{\"query\":\"SQLite\"}", result.ToolCalls[0].ArgumentsJson);
    }

    [Fact]
    public async Task McpStdioServer_ValidatesJsonRpcVersion_AndSurvivesInternalExceptionsWithMinus32603()
    {
        var throwingRepo = new ThrowingReadRepository();
        var readTools = new TodoReadTools(throwingRepo, TimeProvider.System);
        var validator = new ActionPlanValidator(throwingRepo);
        using var errWriter = new StringWriter();
        var server = new McpStdioServer(readTools, validator, errWriter);

        // Missing jsonrpc: "2.0" -> -32600
        var badRpc = await server.HandleLineAsync("""{"id":1,"method":"ping"}""");
        using (var doc = JsonDocument.Parse(badRpc!))
        {
            Assert.Equal(-32600, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        }

        // Unhandled repo exception during validate_action_plan -> -32603 (does NOT crash server!)
        var errResp = await server.HandleLineAsync(
            """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"validate_action_plan","arguments":{"plan_json":"{\"summary\":\"s\",\"actions\":[{\"type\":\"Complete\",\"targetTaskId\":\"11111111-1111-1111-1111-111111111111\"}]}"}}}""");
        using (var doc = JsonDocument.Parse(errResp!))
        {
            Assert.Equal(-32603, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        }

        Assert.Contains("Simulated database crash", errWriter.ToString());

        // Server remains alive for subsequent ping health check.
        var pingResp = await server.HandleLineAsync("""{"jsonrpc":"2.0","id":3,"method":"ping"}""");
        using (var doc = JsonDocument.Parse(pingResp!))
        {
            Assert.Equal("ok", doc.RootElement.GetProperty("result").GetProperty("status").GetString());
        }
    }

    private static void CleanupDb(string path)
    {
        foreach (var suffix in new[] { string.Empty, "-wal", "-shm" })
        {
            var file = path + suffix;
            if (File.Exists(file))
            {
                try { File.Delete(file); } catch { /* best-effort */ }
            }
        }
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    private sealed class SynchronousProgress(Action<string> callback) : IProgress<string>
    {
        public void Report(string value) => callback(value);
    }

    private sealed class ConstantEmbeddingProvider(string modelName, float[] vector) : IEmbeddingProvider
    {
        public string ModelName { get; } = modelName;
        public int Dimensions => vector.Length;
        public Task<float[]> EmbedAsync(string text, CancellationToken cancellationToken = default) => Task.FromResult(vector);
    }

    private sealed class ThrowingEmbeddingProvider : IEmbeddingProvider
    {
        public string ModelName => "remote-broken-embedding";
        public int Dimensions => 4;
        public Task<float[]> EmbedAsync(string text, CancellationToken cancellationToken = default) =>
            throw new HttpRequestException("Simulated embedding endpoint outage");
    }

    private sealed class ThrowingReadRepository : ITodoReadRepository
    {
        public Task<TodoItem?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Simulated database crash");
        public Task<IReadOnlyList<TodoItem>> GetByIdsAsync(IEnumerable<Guid> ids, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Simulated database crash");
        public Task<IReadOnlyList<TodoItem>> ListAllTasksAsync(CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Simulated database crash");
        public Task<IReadOnlyList<TodoItem>> QueryAsync(TodoQuery query, DateOnly today, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Simulated database crash");
        public Task<bool> HasActiveTitleAsync(string title, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);

        public Task<IReadOnlyList<TodoItem>> SearchAsync(string searchText, int limit = 50, bool includeArchived = false, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Simulated database crash");
        public Task<IReadOnlyList<TodoItem>> ListOverdueAsync(DateOnly today, int limit = 50, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Simulated database crash");
        public Task<IReadOnlyList<TodoItem>> ListTasksByAssigneeAsync(Guid assigneeId, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Simulated database crash");
        public Task<WorkloadSummary> GetWorkloadSummaryAsync(DateOnly today, Guid? assigneeId = null, CancellationToken cancellationToken = default, bool includeUnassigned = false) =>
            throw new InvalidOperationException("Simulated database crash");
        public Task<IReadOnlyList<TeamMember>> ListTeamMembersAsync(bool activeOnly = true, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Simulated database crash");
        public Task<TeamMember?> GetTeamMemberByIdAsync(Guid id, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Simulated database crash");
        public Task<IReadOnlyList<TeamMemberWorkload>> GetTeamWorkloadAsync(DateOnly today, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Simulated database crash");
    }
}
