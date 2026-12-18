using System.Net;
using TodoAgent.Agent.Llm;
using TodoAgent.Agent.Orchestration;
using TodoAgent.Agent.Tools;
using TodoAgent.Agent.Validation;
using TodoAgent.Domain.Models;
using TodoAgent.Infrastructure.Persistence;

namespace TodoAgent.Tests.Agent;

public sealed class AgentContextWindowTests
{
    [Fact]
    public void OversizedToolResult_KeepsValidJsonAndTruncationMarker()
    {
        var hugeToolContent = new string('A', 6000);
        var messages = new List<LlmMessage>
        {
            new(LlmRole.System, "sys"),
            new(LlmRole.User, "prompt"),
            new(LlmRole.Assistant, null, [new LlmToolCall("c1", "search_tasks", "{}")]),
            new(LlmRole.Tool, hugeToolContent, ToolCallId: "c1", ToolName: "search_tasks"),
        };
        var modified = AgentContextWindow.TrimContextWindowIfNeeded(messages, maxContextChars: 1000);
        Assert.True(modified > 0);
        Assert.Contains("[truncated to fit context window]", messages[3].Content!);
        using var truncated = System.Text.Json.JsonDocument.Parse(messages[3].Content!);
        Assert.True(truncated.RootElement.GetProperty("truncated").GetBoolean());
        Assert.True(messages[3].Content!.Length < 1000);
    }

    [Fact]
    public void TokenEstimate_AccountsForChineseText()
    {
        Assert.True(TokenEstimator.EstimateText("实验室组会") > TokenEstimator.EstimateText("hello"));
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

        var measured = AgentContextWindow.MeasureMessageChars(messages[2]);
        Assert.True(measured >= 800, "ToolCalls arguments must be counted toward context budget.");

        var removed = AgentContextWindow.TrimContextWindowIfNeeded(messages, maxContextChars: 400);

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
    public async Task FirstTurnBudgetRejectsBeforeIssuingHttpRequest()
    {
        using var repo = new SqliteTodoRepository("Data Source=:memory:");
        await repo.InitializeAsync();
        var sent = false;
        using var http = new HttpClient(new TestHttpHandler((_, _) =>
        {
            sent = true;
            throw new InvalidOperationException("Unexpected API call.");
        }));
        var client = new OpenAiCompatibleLlmClient(http, new LlmClientOptions("https://chat.invalid", "test", ""));
        var planner = new TaskPlanningAgent(client, new TodoReadTools(repo), new ActionPlanValidator(repo),
            options: new TaskPlanningAgentOptions(MaxTotalTokens: 512, MaxContextChars: 48_000));
        var result = await planner.PlanAsync(new string('任', 2048));
        Assert.False(result.Succeeded);
        Assert.False(sent);
        Assert.Contains("token budget", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }
}
