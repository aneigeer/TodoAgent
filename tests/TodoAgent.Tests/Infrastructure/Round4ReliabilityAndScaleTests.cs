using System.Collections.Concurrent;
using System.Diagnostics;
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
using TodoAgent.Domain.Undo;
using TodoAgent.Infrastructure.Persistence;
using TodoAgent.Infrastructure.Search;
using TodoAgent.Infrastructure.Sync;
using TodoAgent.McpServer;

namespace TodoAgent.Tests.Infrastructure;

public sealed class Round4ReliabilityAndScaleTests
{
    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task OpenAiCompatibleEmbeddingProvider_DoesNotRetryNonTransient4xxErrors(HttpStatusCode status)
    {
        var callCount = 0;
        var handler = new StubHandler((_, _) =>
        {
            callCount++;
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent("""{"error":"auth or bad request"}"""),
            });
        });

        using var httpClient = new HttpClient(handler);
        var provider = new OpenAiCompatibleEmbeddingProvider(httpClient, "https://example.invalid/v1", "text-embedding-3-small", "bad-key");

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => provider.EmbedAsync("hello"));
        Assert.Equal(status, ex.StatusCode);
        Assert.Equal(1, callCount); // Bug #21 fixed: zero wasted retries on 400/401/403!
    }

    [Fact]
    public async Task LanTeamSyncHost_ConcurrentSameVersionUpdate_ExactlyOneWinsAndOneGets409_AndRevisionsPersist()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"todoagent-409-race-{Guid.NewGuid():N}.db");
        try
        {
            using var repo = SqliteTodoRepository.FromDatabasePath(dbPath);
            await repo.InitializeAsync();
            var now = DateTimeOffset.UtcNow;

            var leader = TeamMember.Create("Leader", TeamRole.Leader, now);
            await repo.UpsertTeamMemberAsync(leader);

            string token;
            string fingerprint;
            TodoItem delegatedTask;
            long revisionBeforeRestart;

            await using (var host1 = new LanTeamSyncHost(repo))
            {
                await host1.StartAsync(0, "123456");
                fingerprint = host1.CertificateFingerprint;
                using var http = CreatePinnedHttpClient(fingerprint);
                var baseUrl = $"https://127.0.0.1:{host1.BoundPort}";

                var joinReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/team/join")
                {
                    Content = new StringContent("""{"memberName":"Alice","skills":["backend"],"deviceCredential":"device-secret-1234567890"}""", Encoding.UTF8, "application/json"),
                };
                joinReq.Headers.Add(TeamSyncMapper.PairingCodeHeader, "123456");
                var joinResp = await http.SendAsync(joinReq);
                Assert.Equal(HttpStatusCode.OK, joinResp.StatusCode);
                var joined = JsonSerializer.Deserialize<SyncJoinResponse>(
                    await joinResp.Content.ReadAsStringAsync(),
                    new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
                token = joined.SessionToken;

                delegatedTask = TodoItem.Create(
                    "Concurrent Task",
                    now,
                    notes: "initial",
                    assigneeId: joined.MemberId,
                    assigneeName: joined.MemberName,
                    assignedById: leader.Id,
                    assignedByName: leader.Name);
                await repo.AddAsync(delegatedTask);

                // Fire two simultaneous task-update requests with the EXACT same ExpectedUpdatedAt.
                Task<HttpResponseMessage> SendUpdate(string note)
                {
                    var clone = delegatedTask.Clone();
                    clone.UpdateDetails(now.AddSeconds(1), notes: note);
                    var payload = JsonSerializer.Serialize(
                        new SyncTaskUpdateRequest(TeamSyncMapper.ToDto(clone), ExpectedUpdatedAt: delegatedTask.UpdatedAt),
                        new JsonSerializerOptions(JsonSerializerDefaults.Web));
                    var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/sync/task-update")
                    {
                        Content = new StringContent(payload, Encoding.UTF8, "application/json"),
                    };
                    req.Headers.Add(TeamSyncMapper.MemberTokenHeader, token);
                    return http.SendAsync(req);
                }

                var responses = await Task.WhenAll(SendUpdate("edit-A"), SendUpdate("edit-B"));
                var statuses = responses.Select(r => r.StatusCode).OrderBy(s => (int)s).ToArray();
                Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Conflict], statuses);

                var okResp = responses.First(r => r.StatusCode == HttpStatusCode.OK);
                var okBody = JsonSerializer.Deserialize<SyncTaskUpdateResponse>(
                    await okResp.Content.ReadAsStringAsync(),
                    new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
                revisionBeforeRestart = okBody.Revision;
                Assert.True(revisionBeforeRestart >= 2);
                await host1.StopAsync();
            }

            // Restart a brand-new host over the same SQLite DB -> revision MUST NOT reset to 1 (#23).
            await using var host2 = new LanTeamSyncHost(repo);
            await host2.StartAsync(0, "123456");
            using var http2 = CreatePinnedHttpClient(host2.CertificateFingerprint);
            var snapReq = new HttpRequestMessage(HttpMethod.Get, $"https://127.0.0.1:{host2.BoundPort}/api/sync/snapshot?since=0");
            snapReq.Headers.Add(TeamSyncMapper.MemberTokenHeader, token);
            var snapResp = await http2.SendAsync(snapReq);
            Assert.Equal(HttpStatusCode.OK, snapResp.StatusCode);
            var snap = JsonSerializer.Deserialize<SyncSnapshotResponse>(
                await snapResp.Content.ReadAsStringAsync(),
                new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            Assert.True(snap.Revision >= revisionBeforeRestart);
            await host2.StopAsync();
        }
        finally
        {
            CleanupDb(dbPath);
        }
    }

    [Fact]
    public async Task SqliteBigramFts_IndexedTags_UnboundedSearchOver600Tasks_AndNonBlockingRemoteReadPath()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"todoagent-scale-{Guid.NewGuid():N}.db");
        try
        {
            using var repo = SqliteTodoRepository.FromDatabasePath(dbPath);
            await repo.InitializeAsync();
            var now = DateTimeOffset.UtcNow;

            // Insert 620 tasks so the tail task sits beyond the old 500-task cutoff (#13).
            var tailTask = TodoItem.Create(
                "实验室组会 AI 面试复盘",
                now.AddMinutes(-999),
                notes: "超 500 条验证",
                tags: ["special-tag", "ai"]);
            for (var i = 0; i < 619; i++)
            {
                await repo.AddAsync(TodoItem.Create($"常规工作项 {i:D4}", now.AddMinutes(-i), tags: ["bulk"]));
            }

            await repo.AddAsync(tailTask);

            // 1. 2-char Chinese ("组会") and mixed short token ("AI 面试") use bigram FTS5 BM25 (#16).
            var cjkHits = await repo.SearchAsync("组会", limit: 10);
            Assert.Contains(cjkHits, t => t.Id == tailTask.Id);
            var mixedHits = await repo.SearchAsync("AI 面试", limit: 10);
            Assert.Contains(mixedHits, t => t.Id == tailTask.Id);

            // 2. Indexed todo_tags lookup (#25).
            var tagHits = await repo.QueryAsync(new TodoQuery(view: TodoViewFilter.All, tag: "special-tag"), DateOnly.FromDateTime(DateTime.UtcNow));
            Assert.Single(tagHits);
            Assert.Equal(tailTask.Id, tagHits[0].Id);

            // 3. Unbounded vector search finds task #620 (no 500-task cutoff, #13).
            using var localHybrid = new SqliteHybridSearchService(repo, new LocalHashEmbeddingProvider());
            await localHybrid.WarmIndexAsync();
            var tailHybrid = await localHybrid.SearchHybridAsync("实验室组会 AI 面试复盘", limit: 5);
            Assert.Contains(tailHybrid, h => h.Task.Id == tailTask.Id);

            // 4. Remote provider (IsLocalFast=false) does NOT block hot SearchAsync on slow remote batch indexing (#15).
            var slowRemote = new SlowRemoteEmbeddingProvider(TimeSpan.FromSeconds(5));
            using var remoteHybrid = new SqliteHybridSearchService(repo, slowRemote);
            var sw = Stopwatch.StartNew();
            var fastHits = await remoteHybrid.SearchHybridAsync("组会", limit: 5);
            sw.Stop();
            Assert.Contains(fastHits, h => h.Task.Id == tailTask.Id);
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"Hot search blocked for {sw.ElapsedMilliseconds}ms on remote provider!");
        }
        finally
        {
            CleanupDb(dbPath);
        }
    }

    [Fact]
    public async Task AgentHardening_PreFlightTokenBudget_SinglePayloadTruncation_DuplicateCreateGuard_AndAuditHistory()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"todoagent-agent-r4-{Guid.NewGuid():N}.db");
        try
        {
            using var repo = SqliteTodoRepository.FromDatabasePath(dbPath);
            await repo.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            await repo.AddAsync(TodoItem.Create("现有任务标题", now));

            // 1. Single-payload truncation when groups.Count <= 1 (#8).
            var hugeToolContent = new string('A', 6000);
            var messages = new List<LlmMessage>
            {
                new(LlmRole.System, "sys"),
                new(LlmRole.User, "prompt"),
                new(LlmRole.Assistant, null, [new LlmToolCall("c1", "search_tasks", "{}")]),
                new(LlmRole.Tool, hugeToolContent, ToolCallId: "c1", ToolName: "search_tasks"),
            };
            var modified = AgentLoopRunner.TrimContextWindowIfNeeded(messages, maxContextChars: 1000);
            Assert.True(modified > 0);
            Assert.Contains("[truncated to fit context window]", messages[3].Content!);
            using var truncated = System.Text.Json.JsonDocument.Parse(messages[3].Content!);
            Assert.True(truncated.RootElement.GetProperty("truncated").GetBoolean());
            Assert.True(messages[3].Content!.Length < 1000);

            // 2. CJK/JSON TokenEstimator differentiates CJK from ASCII (#7).
            Assert.True(TokenEstimator.EstimateText("实验室组会") > TokenEstimator.EstimateText("hello"));

            // 3. Duplicate Create idempotency guard (#11).
            var validator = new ActionPlanValidator(repo);
            var dupExisting = await validator.ValidateAsync("""{"summary":"dup","actions":[{"type":"Create","title":"现有任务标题"}]}""");
            Assert.False(dupExisting.IsValid);
            Assert.Contains(dupExisting.Errors, e => e.Contains("idempotency", StringComparison.OrdinalIgnoreCase));

            var dupInPlan = await validator.ValidateAsync("""{"summary":"dup2","actions":[{"type":"Create","title":"全新任务"},{"type":"Create","title":"全新任务"}]}""");
            Assert.False(dupInPlan.IsValid);
            Assert.Contains(dupInPlan.Errors, e => e.Contains("Duplicate Create", StringComparison.OrdinalIgnoreCase));

            // 4. Multi-run agent_runs audit history (#6).
            var id1 = Guid.NewGuid();
            var id2 = Guid.NewGuid();
            await repo.SavePendingAgentRunAsync(id1, "{}", "{}", now);
            await repo.SavePendingAgentRunAsync(id2, "{}", "{}", now.AddSeconds(1));
            await repo.MarkPendingAgentRunsAsync("applied", now.AddSeconds(2));
            var history = await repo.ListRecentRunsAsync(10);
            Assert.Equal(2, history.Count);
            Assert.Contains(history, r => r.RunId == id1 && r.Status == "superseded");
            Assert.Contains(history, r => r.RunId == id2 && r.Status == "applied");
        }
        finally
        {
            CleanupDb(dbPath);
        }
    }

    [Fact]
    public async Task SseMidStreamTimeout_DoesNotRetryAndDuplicateEmittedOutput()
    {
        var attempts = 0;
        var handler = new StubHandler((_, _) =>
        {
            attempts++;
            var stream = new PartialThenTimeoutStream("data: {\"model\":\"m\",\"choices\":[{\"delta\":{\"content\":\"PARTIAL\"}}]}\n\n");
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(stream),
            };
            resp.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream");
            return Task.FromResult(resp);
        });

        using var httpClient = new HttpClient(handler);
        var client = new OpenAiCompatibleLlmClient(
            httpClient,
            new LlmClientOptions("https://example.invalid/v1", "m", "k", TimeoutSeconds: 1, MaxTransientRetries: 2),
            delayAsync: (_, _) => Task.CompletedTask);

        var chunks = new List<string>();
        var request = new LlmCompletionRequest(
            [new LlmMessage(LlmRole.User, "hi")],
            [],
            OnStreamChunk: new SyncProgress(c => chunks.Add(c)));

        await Assert.ThrowsAsync<TimeoutException>(() => client.CompleteAsync(request));
        Assert.Equal(1, attempts); // Bug #9 fixed: never retries after partial tokens were already emitted!
        Assert.Equal(["PARTIAL"], chunks);
    }

    [Fact]
    public async Task UndoService_SurfacesPersistenceErrorsViaEvent()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"todoagent-undo-err-{Guid.NewGuid():N}.db");
        try
        {
            using var repo = SqliteTodoRepository.FromDatabasePath(dbPath);
            await repo.InitializeAsync();

            var errorTcs = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var undo = new UndoService(
                repo,
                historyStore: new ThrowingUndoHistoryStore(),
                onPersistenceError: ex => errorTcs.TrySetResult(ex));

            var item = TodoItem.Create("t", DateTimeOffset.UtcNow);
            undo.Push(UndoBatch.ForDeletedTask(item, DateTimeOffset.UtcNow));

            var surfaced = await errorTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Contains("disk full", surfaced.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            CleanupDb(dbPath);
        }
    }

    [Fact]
    public async Task AgentTelemetryExporter_BatchesBothOtlpTracesAndMetrics()
    {
        var receivedPaths = new ConcurrentBag<string>();
        var handler = new OtlpHandler(receivedPaths);

        using var httpClient = new HttpClient(handler);
        await using var exporter = new AgentTelemetryExporter(
            otlpEndpoint: "https://otel.example.invalid",
            otlpHttpClient: httpClient);

        using (var span = AgentTelemetry.ActivitySource.StartActivity("gen_ai.test"))
        {
            span?.SetTag("gen_ai.request.model", "deepseek-flash");
            span?.SetStatus(ActivityStatusCode.Error, "simulated");
        }

        AgentTelemetry.LlmTokensTotal.Add(42, new KeyValuePair<string, object?>("gen_ai.request.model", "deepseek-flash"));
        await exporter.FlushAsync();

        Assert.Contains("/v1/traces", receivedPaths);
        Assert.Contains("/v1/metrics", receivedPaths);
    }

    [Fact]
    public async Task McpStdioServer_SupportsConcurrentDispatch_InitHandshake_Cancellation_ResourcesAndPrompts()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowRepo = new BlockingSearchRepository(gate.Task);
        var tools = new TodoReadTools(slowRepo, TimeProvider.System);
        var validator = new ActionPlanValidator(slowRepo);
        var server = new McpStdioServer(tools, validator, requireInitializeHandshake: true);

        // 1. Rejects tools/list before initialize handshake (-32002).
        var preInit = await server.HandleLineAsync("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""");
        using (var doc = JsonDocument.Parse(preInit!))
        {
            Assert.Equal(-32002, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        }

        // 2. Initialize handshake unlocks tools, resources, and prompts.
        var initResp = await server.HandleLineAsync("""{"jsonrpc":"2.0","id":2,"method":"initialize"}""");
        Assert.Contains("\"resources\"", initResp!);
        Assert.Contains("\"prompts\"", initResp!);

        var resList = await server.HandleLineAsync("""{"jsonrpc":"2.0","id":3,"method":"resources/list"}""");
        Assert.Contains("todoagent://schemas/action-plan", resList!);

        var resRead = await server.HandleLineAsync("""{"jsonrpc":"2.0","id":4,"method":"resources/read","params":{"uri":"todoagent://schemas/action-plan"}}""");
        Assert.Contains("SplitSubtasks", resRead!);

        var promptsList = await server.HandleLineAsync("""{"jsonrpc":"2.0","id":5,"method":"prompts/list"}""");
        Assert.Contains("overdue_triage", promptsList!);

        var promptGet = await server.HandleLineAsync("""{"jsonrpc":"2.0","id":6,"method":"prompts/get","params":{"name":"overdue_triage"}}""");
        Assert.Contains(PromptRegistry.CurrentPromptVersion, promptGet!);

        // 3. Concurrent dispatch & notifications/cancelled: slow search does NOT block ping, and cancel aborts it!
        var slowCallTask = server.HandleLineAsync("""{"jsonrpc":"2.0","id":99,"method":"tools/call","params":{"name":"search_tasks","arguments":{"query":"slow"}}}""");
        var pingResp = await server.HandleLineAsync("""{"jsonrpc":"2.0","id":100,"method":"ping"}""");
        Assert.Contains("\"status\":\"ok\"", pingResp!);
        Assert.False(slowCallTask.IsCompleted);

        await server.HandleLineAsync("""{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":99}}""");
        var cancelledResp = await slowCallTask.WaitAsync(TimeSpan.FromSeconds(5));
        using (var doc = JsonDocument.Parse(cancelledResp!))
        {
            Assert.Equal(-32800, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        }
    }

    private static HttpClient CreatePinnedHttpClient(string expectedFingerprint)
    {
        var handler = new SocketsHttpHandler
        {
            SslOptions =
            {
                RemoteCertificateValidationCallback = (_, cert, _, _) =>
                    cert is not null
                    && string.Equals(
                        LanTlsCertificateHelper.ComputeSha256Fingerprint(cert),
                        expectedFingerprint,
                        StringComparison.OrdinalIgnoreCase),
            },
        };
        return new HttpClient(handler);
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

    private sealed class OtlpHandler(ConcurrentBag<string> paths) : HttpMessageHandler
    {
        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            paths.Add(request.RequestUri!.AbsolutePath);
            Assert.Equal("application/x-protobuf", request.Content!.Headers.ContentType!.MediaType);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(Send(request, cancellationToken));
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            fn(request, cancellationToken);
    }

    private sealed class SyncProgress(Action<string> cb) : IProgress<string>
    {
        public void Report(string value) => cb(value);
    }

    private sealed class SlowRemoteEmbeddingProvider(TimeSpan delay) : IEmbeddingProvider
    {
        public string ModelName => "remote-slow-embedding";
        public int Dimensions => 4;
        public bool IsLocalFast => false;

        public async Task<float[]> EmbedAsync(string text, CancellationToken cancellationToken = default)
        {
            await Task.Delay(delay, cancellationToken);
            return [1f, 0f, 0f, 0f];
        }
    }

    private sealed class PartialThenTimeoutStream(string firstChunk) : Stream
    {
        private readonly byte[] _chunk = Encoding.UTF8.GetBytes(firstChunk);
        private bool _sentFirst;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => 0;
        public override long Position { get; set; }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_sentFirst)
            {
                _sentFirst = true;
                _chunk.CopyTo(buffer);
                return _chunk.Length;
            }

            await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
            return 0;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class ThrowingUndoHistoryStore : IUndoHistoryStore
    {
        public Task<(IReadOnlyList<UndoBatch> UndoStack, IReadOnlyList<UndoBatch> RedoStack)> LoadUndoHistoryAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<(IReadOnlyList<UndoBatch>, IReadOnlyList<UndoBatch>)>(([], []));

        public Task SaveUndoHistoryAsync(IReadOnlyList<UndoBatch> undoStack, IReadOnlyList<UndoBatch> redoStack, CancellationToken cancellationToken = default) =>
            throw new IOException("Simulated disk full error");
    }

    private sealed class BlockingSearchRepository(Task blocker) : ITodoReadRepository
    {
        public Task<TodoItem?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) => Task.FromResult<TodoItem?>(null);
        public Task<IReadOnlyList<TodoItem>> GetByIdsAsync(IEnumerable<Guid> ids, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<TodoItem>>([]);
        public Task<IReadOnlyList<TodoItem>> ListAllTasksAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<TodoItem>>([]);
        public Task<IReadOnlyList<TodoItem>> QueryAsync(TodoQuery query, DateOnly today, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<TodoItem>>([]);
        public Task<bool> HasActiveTitleAsync(string title, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);

        public async Task<IReadOnlyList<TodoItem>> SearchAsync(string searchText, int limit = 50, bool includeArchived = false, CancellationToken cancellationToken = default)
        {
            await blocker.WaitAsync(cancellationToken);
            return [];
        }
        public Task<IReadOnlyList<TodoItem>> ListOverdueAsync(DateOnly today, int limit = 50, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<TodoItem>>([]);
        public Task<IReadOnlyList<TodoItem>> ListTasksByAssigneeAsync(Guid assigneeId, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<TodoItem>>([]);
        public Task<WorkloadSummary> GetWorkloadSummaryAsync(DateOnly today, Guid? assigneeId = null, CancellationToken cancellationToken = default, bool includeUnassigned = false) =>
            Task.FromResult(new WorkloadSummary(today, 0, 0, 0, 0, 0, 0, 0, 0, new Dictionary<TodoPriority, int>()));
        public Task<IReadOnlyList<TeamMember>> ListTeamMembersAsync(bool activeOnly = true, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<TeamMember>>([]);
        public Task<TeamMember?> GetTeamMemberByIdAsync(Guid id, CancellationToken cancellationToken = default) => Task.FromResult<TeamMember?>(null);
        public Task<IReadOnlyList<TeamMemberWorkload>> GetTeamWorkloadAsync(DateOnly today, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<TeamMemberWorkload>>([]);
    }
}
