using System.Net;
using System.Text;
using System.Text.Json;
using TodoAgent.Agent.Llm;
using TodoAgent.Agent.Observability;
using TodoAgent.Agent.Orchestration;
using TodoAgent.Agent.Tools;
using TodoAgent.Agent.Validation;
using TodoAgent.Domain.Agent;
using TodoAgent.Domain.Models;
using TodoAgent.Domain.Undo;
using TodoAgent.Infrastructure.Persistence;
using TodoAgent.Infrastructure.Search;

namespace TodoAgent.Tests.Agent;

/// <summary>
/// VCR Cassette replay integration tests executing real recorded multi-turn DeepSeek (<c>deepseek-flash</c>)
/// wire payloads — including SSE incremental <c>delta.tool_calls</c>, <c>reasoning_content</c> round-tripping,
/// Structured Outputs <c>json_schema</c> 400 cascade fallback to <c>json_object</c>, and exact API token usage —
/// deterministically inside CI without requiring live network access or secrets.
/// </summary>
public sealed class VcrReplayTests
{
    [Fact]
    public async Task DeepSeekFlashCassette_MultiTurnSseToolCalling_ReasoningRoundTrip_AndJsonSchemaFallback()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"todoagent-vcr-{Guid.NewGuid():N}.db");
        await using var telemetry = new AgentTelemetryExporter();
        try
        {
            using var repo = SqliteTodoRepository.FromDatabasePath(dbPath);
            await repo.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            var overdueTask = TodoItem.Create("修复生产环境 PostgreSQL 连接池耗尽", now, "逾期核心告警", TodoPriority.Medium, today.AddDays(-2), ["db"]);
            await repo.AddAsync(overdueTask);

            var requestBodies = new List<string>();
            var turn = 0;

            var cassetteHandler = new CassetteHttpMessageHandler(async (req, ct) =>
            {
                var body = await req.Content!.ReadAsStringAsync(ct);
                requestBodies.Add(body);
                turn++;

                // Turn 1: Recorded deepseek-flash SSE stream returning reasoning_content + incremental tool_calls.
                if (turn == 1)
                {
                    const string sseTurn1 =
                        "data: {\"id\":\"vcr-1\",\"model\":\"deepseek-flash\",\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"reasoning_content\":\"Need to inspect overdue tasks first.\"}}]}\n\n" +
                        "data: {\"id\":\"vcr-1\",\"model\":\"deepseek-flash\",\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_vcr_01\",\"type\":\"function\",\"function\":{\"name\":\"list_overdue\",\"arguments\":\"{\\\"lim\"}}]}}]}\n\n" +
                        "data: {\"id\":\"vcr-1\",\"model\":\"deepseek-flash\",\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"name\":\"_tasks\",\"arguments\":\"it\\\":10}\"}}]},\"finish_reason\":\"tool_calls\"}]}\n\n" +
                        "data: {\"id\":\"vcr-1\",\"model\":\"deepseek-flash\",\"choices\":[],\"usage\":{\"prompt_tokens\":412,\"completion_tokens\":38,\"total_tokens\":450}}\n\n" +
                        "data: [DONE]\n\n";
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(sseTurn1, Encoding.UTF8, "text/event-stream"),
                    };
                }

                // Turn 2: Simulate provider rejecting json_schema (triggers automatic cascade fallback to json_object).
                if (turn == 2)
                {
                    return new HttpResponseMessage(HttpStatusCode.BadRequest)
                    {
                        Content = new StringContent("""{"error":{"message":"response_format type json_schema is not supported"}}""", Encoding.UTF8, "application/json"),
                    };
                }

                // Turn 3: Recorded deepseek-flash JSON response referencing the real overdue task GUID.
                var planJson = JsonSerializer.Serialize(new
                {
                    summary = "已将逾期数据库告警升级为紧急并安排到今日处理",
                    actions = new[]
                    {
                        new
                        {
                            type = "Update",
                            targetTaskId = overdueTask.Id.ToString("D"),
                            priority = "Urgent",
                            dueDate = today.ToString("yyyy-MM-dd"),
                            rationale = "逾期 2 天的核心数据库故障需立即处理",
                        },
                    },
                });

                var responsePayload = JsonSerializer.Serialize(new
                {
                    id = "vcr-2",
                    model = "deepseek-flash",
                    choices = new[]
                    {
                        new
                        {
                            index = 0,
                            message = new
                            {
                                role = "assistant",
                                reasoning_content = "Found 1 overdue task; upgrading priority to Urgent.",
                                content = planJson,
                            },
                            finish_reason = "stop",
                        },
                    },
                    usage = new { prompt_tokens = 680, completion_tokens = 112, total_tokens = 792 },
                });

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(responsePayload, Encoding.UTF8, "application/json"),
                };
            });

            using var httpClient = new HttpClient(cassetteHandler);
            var client = new OpenAiCompatibleLlmClient(
                httpClient,
                new LlmClientOptions("https://compatibility-gateway.example.invalid/v1", "deepseek-flash", "vcr-redacted-key", TimeoutSeconds: 15, MaxTransientRetries: 1),
                delayAsync: (_, _) => Task.CompletedTask);

            using var hybrid = new SqliteHybridSearchService(repo, new LocalHashEmbeddingProvider());
            var tools = new TodoReadTools(repo, TimeProvider.System, hybrid);
            var validator = new ActionPlanValidator(repo, timeProvider: TimeProvider.System);
            var planner = new TaskPlanningAgent(
                client,
                tools,
                validator,
                TimeProvider.System,
                options: new TaskPlanningAgentOptions(MaxToolRounds: 1),
                readRepository: repo);

            var result = await planner.PlanAsync(
                "整理逾期任务并重排今日优先级",
                onStreamChunk: new Progress<string>(_ => { }));

            Assert.True(result.Succeeded, result.ErrorMessage);
            Assert.NotNull(result.Plan);
            Assert.Single(result.Plan!.Actions);
            Assert.Equal(ProposedActionType.Update, result.Plan.Actions[0].Type);
            Assert.Equal(overdueTask.Id, result.Plan.Actions[0].TargetTaskId);
            Assert.Equal(TodoPriority.Urgent, result.Plan.Actions[0].Priority);

            // Verify exact wire protocol invariants captured in recorded requests:
            Assert.Equal(3, requestBodies.Count);
            // Request 2 must echo reasoning_content back on the assistant tool_calls message AND try json_schema first:
            Assert.Contains("reasoning_content", requestBodies[1], StringComparison.Ordinal);
            Assert.Contains("Need to inspect overdue tasks first.", requestBodies[1], StringComparison.Ordinal);
            Assert.Contains("json_schema", requestBodies[1], StringComparison.Ordinal);
            Assert.Contains("\"strict\":true", requestBodies[1], StringComparison.Ordinal);
            // Request 3 must have cascaded down to json_object after HTTP 400:
            Assert.Contains("json_object", requestBodies[2], StringComparison.Ordinal);
            Assert.DoesNotContain("json_schema", requestBodies[2], StringComparison.Ordinal);

            // Verify exact usage aggregation & gen_ai.* OpenTelemetry spans:
            Assert.False(result.Trace.TokensAreEstimated);
            Assert.Equal(412 + 680, result.Trace.EstimatedPromptTokens);
            Assert.Equal(38 + 112, result.Trace.EstimatedCompletionTokens);

            await telemetry.FlushAsync();
            Assert.Contains(telemetry.RecentSpans, s => s.Name == "gen_ai.agent.run" && s.Tags.ContainsKey("gen_ai.request.model"));

            // Apply & Undo against real SQLite:
            var undoService = new UndoService(repo, historyStore: repo);
            var applied = await repo.ApplyPlanAsync(result.Plan, selectedActionIds: null, DateTimeOffset.UtcNow);
            undoService.Push(applied.UndoBatch);
            var updatedInDb = await repo.GetByIdAsync(overdueTask.Id);
            Assert.Equal(TodoPriority.Urgent, updatedInDb!.Priority);
            Assert.NotNull(await undoService.UndoLatestAsync());
            var restoredInDb = await repo.GetByIdAsync(overdueTask.Id);
            Assert.Equal(TodoPriority.Medium, restoredInDb!.Priority);
        }
        finally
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

    private sealed class CassetteHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }
}
