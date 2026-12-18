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
using TodoAgent.Infrastructure.Search;

namespace TodoAgent.Tests.Agent;

/// <summary>
/// Deterministic multi-turn wire protocol tests covering SSE incremental <c>delta.tool_calls</c>,
/// <c>reasoning_content</c> round-tripping, <c>json_schema</c> 400 fallback to <c>json_object</c>,
/// usage accounting, and SQLite Apply/Undo integration.
/// </summary>
public sealed class LlmProtocolReplayTests
{
    [Fact]
    public async Task MultiTurnSseToolCalling_ReasoningRoundTrip_AndJsonSchemaFallback()
    {
        using var db = new TestDatabase();
        await using var telemetry = new AgentTelemetryExporter();
        using var repo = db.Open();
        await repo.InitializeAsync();

        var now = DateTimeOffset.UtcNow;
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var overdueTask = TodoItem.Create("修复生产环境 PostgreSQL 连接池耗尽", now, "逾期核心告警", TodoPriority.Medium, today.AddDays(-2), ["db"]);
        await repo.AddAsync(overdueTask);

        var requestBodies = new List<string>();
        var turn = 0;

        var handler = new TestHttpHandler(async (req, ct) =>
        {
            requestBodies.Add(await req.Content!.ReadAsStringAsync(ct));
            turn++;

            if (turn == 1)
            {
                const string sseTurn1 =
                    "data: {\"id\":\"turn-1\",\"model\":\"deepseek-flash\",\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"reasoning_content\":\"Need to inspect overdue tasks first.\"}}]}\n\n" +
                    "data: {\"id\":\"turn-1\",\"model\":\"deepseek-flash\",\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_01\",\"type\":\"function\",\"function\":{\"name\":\"list_overdue\",\"arguments\":\"{\\\"lim\"}}]}}]}\n\n" +
                    "data: {\"id\":\"turn-1\",\"model\":\"deepseek-flash\",\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"name\":\"_tasks\",\"arguments\":\"it\\\":10}\"}}]},\"finish_reason\":\"tool_calls\"}]}\n\n" +
                    "data: {\"id\":\"turn-1\",\"model\":\"deepseek-flash\",\"choices\":[],\"usage\":{\"prompt_tokens\":412,\"completion_tokens\":38,\"total_tokens\":450}}\n\n" +
                    "data: [DONE]\n\n";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(sseTurn1, Encoding.UTF8, "text/event-stream"),
                };
            }

            if (turn == 2)
            {
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("""{"error":{"message":"response_format type json_schema is not supported"}}""", Encoding.UTF8, "application/json"),
                };
            }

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
                id = "turn-2",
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

        using var httpClient = new HttpClient(handler);
        var client = new OpenAiCompatibleLlmClient(
            httpClient,
            new LlmClientOptions("https://compatibility-gateway.example.invalid/v1", "deepseek-flash", "test-key", TimeoutSeconds: 15, MaxTransientRetries: 1),
            delayAsync: (_, _) => Task.CompletedTask);

        await using var hybrid = new SqliteHybridSearchService(repo, new LocalHashEmbeddingProvider());
        var tools = new TodoReadTools(repo, TimeProvider.System, hybrid);
        var validator = new ActionPlanValidator(repo, timeProvider: TimeProvider.System);
        var planner = new TaskPlanningAgent(client, tools, validator, TimeProvider.System,
            options: new TaskPlanningAgentOptions(MaxToolRounds: 1), readRepository: repo);

        var result = await planner.PlanAsync("整理逾期任务并重排今日优先级", onStreamChunk: new Progress<string>(_ => { }));

        Assert.True(result.Succeeded, result.ErrorMessage);
        var action = Assert.Single(result.Plan!.Actions);
        Assert.Equal(ProposedActionType.Update, action.Type);
        Assert.Equal(overdueTask.Id, action.TargetTaskId);
        Assert.Equal(TodoPriority.Urgent, action.Priority);

        Assert.Equal(3, requestBodies.Count);
        Assert.Contains("reasoning_content", requestBodies[1], StringComparison.Ordinal);
        Assert.Contains("Need to inspect overdue tasks first.", requestBodies[1], StringComparison.Ordinal);
        Assert.Contains("json_schema", requestBodies[1], StringComparison.Ordinal);
        Assert.Contains("\"strict\":true", requestBodies[1], StringComparison.Ordinal);
        Assert.Contains("json_object", requestBodies[2], StringComparison.Ordinal);
        Assert.DoesNotContain("json_schema", requestBodies[2], StringComparison.Ordinal);

        Assert.False(result.Trace.TokensAreEstimated);
        Assert.Equal(412 + 680, result.Trace.EstimatedPromptTokens);
        Assert.Equal(38 + 112, result.Trace.EstimatedCompletionTokens);

        await telemetry.FlushAsync();
        Assert.Contains(telemetry.RecentSpans, s => s.Name == "gen_ai.agent.run" && s.Tags.ContainsKey("gen_ai.request.model"));

        var undoService = new UndoService(repo, historyStore: repo);
        var applied = await repo.ApplyPlanAsync(result.Plan, null, DateTimeOffset.UtcNow);
        undoService.Push(applied.UndoBatch);
        Assert.Equal(TodoPriority.Urgent, (await repo.GetByIdAsync(overdueTask.Id))!.Priority);
        Assert.NotNull(await undoService.UndoLatestAsync());
        Assert.Equal(TodoPriority.Medium, (await repo.GetByIdAsync(overdueTask.Id))!.Priority);
    }
}
