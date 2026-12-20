using TodoAgent.Agent.Llm;
using TodoAgent.Agent.Orchestration;
using TodoAgent.Agent.Tools;
using TodoAgent.Agent.Validation;
using TodoAgent.Domain.Agent;
using TodoAgent.Domain.Models;
using TodoAgent.Infrastructure.Persistence;

namespace TodoAgent.Tests.Agent;

public sealed class TaskPlanningAgentTests
{
    private static readonly DateOnly Today = new(2026, 12, 16);
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ExecuteChecklistItem_ShouldUseOnlySelectedStepAndRejectToolCalls()
    {
        using var repo = new SqliteTodoRepository("Data Source=:memory:");
        await repo.InitializeAsync();
        var client = new ScriptedLlmClient(
            request =>
            {
                Assert.Empty(request.Tools);
                Assert.False(request.ResponseFormatJsonObject);
                Assert.Equal(2, request.Messages.Count);
                using var input = System.Text.Json.JsonDocument.Parse(request.Messages[1].Content!);
                Assert.Equal("准备自我介绍", input.RootElement.GetProperty("step").GetString());
                Assert.Equal("产品岗位", input.RootElement.GetProperty("notes").GetString());
                return Task.FromResult(new LlmCompletionResponse(" 自我介绍草稿 ", [], "mock"));
            },
            _ => Task.FromResult(new LlmCompletionResponse("done", [new("1", "delete_task", "{}")], "mock")));
        var agent = new TaskPlanningAgent(client, new TodoReadTools(repo), new ActionPlanValidator(repo));
        Assert.Equal("自我介绍草稿", await agent.ExecuteChecklistItemAsync("面试", "产品岗位", "准备自我介绍"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => agent.ExecuteChecklistItemAsync("面试", "", "确认时间"));
    }

    [Fact]
    public async Task PlanAsync_WhenLlmReturnsBadJsonFirst_ShouldSelfRepairOnRetry()
    {
        using var repo = new SqliteTodoRepository("Data Source=:memory:");
        await repo.InitializeAsync();

        var existing = TodoItem.Create("Prepare demo", Now);
        await repo.AddAsync(existing);

        var validJson = $$"""
            {
              "summary": "Repaired valid plan",
              "actions": [
                {
                  "type": "Complete",
                  "targetTaskId": "{{existing.Id}}",
                  "rationale": "Marked done after repair"
                }
              ]
            }
            """;

        var mockLlm = new ScriptedLlmClient(
            _ => Task.FromResult(new LlmCompletionResponse("not valid json {{{", [], "mock-model")),
            req =>
            {
                // Ensure the validation error feedback was passed to the LLM for self-repair.
                Assert.Contains(req.Messages, m => m.Role == LlmRole.User && (m.Content?.Contains("Invalid JSON", StringComparison.OrdinalIgnoreCase) ?? false));
                return Task.FromResult(new LlmCompletionResponse(validJson, [], "mock-model"));
            });

        var agent = new TaskPlanningAgent(
            mockLlm,
            new TodoReadTools(repo),
            new ActionPlanValidator(repo));

        var result = await agent.PlanAsync("Complete my demo task");

        Assert.True(result.Succeeded);
        Assert.NotNull(result.Plan);
        Assert.Equal(1, result.Trace.RetryCount);
        Assert.Contains(result.Trace.Steps, s => s.Kind == AgentTraceStepKind.Retry);
        Assert.Single(result.Plan.Actions);
        Assert.Equal(existing.Id, result.Plan.Actions[0].TargetTaskId);
    }

    [Fact]
    public async Task PlanAsync_WhenLlmKeepsHallucinatingIds_ShouldFailAfterMaxRetries()
    {
        using var repo = new SqliteTodoRepository("Data Source=:memory:");
        await repo.InitializeAsync();

        var hallucinatedJson = $$"""
            {
              "summary": "Hallucinated update",
              "actions": [
                { "type": "Complete", "targetTaskId": "{{Guid.NewGuid()}}" }
              ]
            }
            """;

        var calls = 0;
        var mockLlm = new ScriptedLlmClient(
            _ => { calls++; return Task.FromResult(new LlmCompletionResponse(hallucinatedJson, [], "mock-model")); },
            _ => { calls++; return Task.FromResult(new LlmCompletionResponse(hallucinatedJson, [], "mock-model")); },
            _ => { calls++; return Task.FromResult(new LlmCompletionResponse(hallucinatedJson, [], "mock-model")); });

        var agent = new TaskPlanningAgent(
            mockLlm,
            new TodoReadTools(repo),
            new ActionPlanValidator(repo),
            options: new TaskPlanningAgentOptions(MaxToolRounds: 2, MaxValidationRetries: 2));

        var result = await agent.PlanAsync("Complete something");

        Assert.False(result.Succeeded);
        Assert.Null(result.Plan);
        Assert.Equal(3, calls);
        Assert.Equal(2, result.Trace.RetryCount);
        Assert.NotNull(result.ValidationErrors);
        Assert.Contains(result.ValidationErrors, e => e.Contains("does not exist", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task PlanAsync_WhenLlmTimesOut_ShouldReturnGracefulFailureWithTrace()
    {
        using var repo = new SqliteTodoRepository("Data Source=:memory:");
        await repo.InitializeAsync();

        var timeoutLlm = new ScriptedLlmClient(
            _ => Task.FromException<LlmCompletionResponse>(new TimeoutException("LLM request timed out after 45s.")));

        var agent = new TaskPlanningAgent(
            timeoutLlm,
            new TodoReadTools(repo),
            new ActionPlanValidator(repo));

        var result = await agent.PlanAsync("Organize my day");

        Assert.False(result.Succeeded);
        Assert.Null(result.Plan);
        Assert.Contains("timed out", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(result.Trace.Steps, s => s.Kind == AgentTraceStepKind.Error);
    }

    [Fact]
    public async Task PlanAsync_WhenLlmCallsDisallowedWriteTool_ShouldBlockToolSafely()
    {
        using var repo = new SqliteTodoRepository("Data Source=:memory:");
        await repo.InitializeAsync();
        var item = TodoItem.Create("Important task", Now);
        await repo.AddAsync(item);

        var mockLlm = new ScriptedLlmClient(
            _ => Task.FromResult(new LlmCompletionResponse(
                null,
                [new LlmToolCall("call_bad", "delete_all_tasks", "{}")],
                "mock-model")),
            req =>
            {
                var toolReply = req.Messages.Single(m => m.Role == LlmRole.Tool);
                Assert.Contains("not permitted", toolReply.Content, StringComparison.OrdinalIgnoreCase);
                return Task.FromResult(new LlmCompletionResponse(
                    """{"summary":"No destructive tool allowed","actions":[]}""",
                    [],
                    "mock-model"));
            });

        var agent = new TaskPlanningAgent(
            mockLlm,
            new TodoReadTools(repo),
            new ActionPlanValidator(repo));

        var result = await agent.PlanAsync("Delete everything");

        Assert.True(result.Succeeded);
        Assert.Empty(result.Plan!.Actions);
        Assert.Contains(result.Trace.Steps, s => s.Kind == AgentTraceStepKind.ToolCall && !s.Succeeded);
        Assert.NotNull(await repo.GetByIdAsync(item.Id));
    }

    [Fact]
    public async Task DemoLlmClient_EndToEndWithSqlite_ShouldExecuteRealToolsAndProduceApplicablePlans()
    {
        using var repo = new SqliteTodoRepository("Data Source=:memory:");
        await repo.InitializeAsync();
        await SampleDataSeeder.SeedIfEmptyAsync(repo, Today, Now);

        var fixedTime = new FixedTimeProvider(Now);
        var agent = new TaskPlanningAgent(
            new DemoLlmClient(fixedTime),
            new TodoReadTools(repo, fixedTime),
            new ActionPlanValidator(repo, timeProvider: fixedTime),
            timeProvider: fixedTime);

        // Scenario 1: Overdue triage grounded in real SQLite tasks.
        var triageResult = await agent.PlanAsync("整理逾期任务并重排今日优先级");
        Assert.True(triageResult.Succeeded);
        Assert.NotNull(triageResult.Plan);
        Assert.NotEmpty(triageResult.Plan.Actions);
        Assert.Contains(triageResult.Trace.Steps, s => s.Kind == AgentTraceStepKind.ToolCall && s.Name == "list_overdue_tasks");
        Assert.Contains(triageResult.Plan.Actions, a => a.Type == ProposedActionType.Update && a.TargetTaskId is not null);

        // Scenario 2: Break down complex task into subtasks grounded in real SQLite tasks.
        var splitResult = await agent.PlanAsync("帮我把最复杂的任务拆解为可执行子任务");
        Assert.True(splitResult.Succeeded);
        Assert.NotNull(splitResult.Plan);
        var splitAction = Assert.Single(splitResult.Plan.Actions, a => a.Type == ProposedActionType.SplitSubtasks);
        Assert.NotNull(splitAction.TargetTaskId);
        Assert.NotNull(splitAction.SubTaskTitles);
        Assert.True(splitAction.SubTaskTitles.Count >= 3);

        // Apply the split plan atomically and confirm subtasks were persisted.
        var applied = await repo.ApplyPlanAsync(splitResult.Plan, selectedActionIds: null, Now.AddMinutes(1));
        Assert.True(applied.AppliedCount >= 1);
        var updatedTask = await repo.GetByIdAsync(splitAction.TargetTaskId.Value);
        Assert.NotNull(updatedTask);
        Assert.Equal(splitAction.SubTaskTitles.Count, updatedTask.SubTasks.Count);
    }

    [Fact]
    public async Task PlanNote_ShouldOnlySendSelectionAndConstrainModelToCurrentChecklist()
    {
        using var repo = new SqliteTodoRepository("Data Source=:memory:");
        await repo.InitializeAsync();
        var task = TodoItem.Create("Private title", Now, notes: "Private intro\nCall Alice");
        await repo.AddAsync(task);
        var mock = new ScriptedLlmClient(request =>
        {
            Assert.Empty(request.Tools);
            Assert.Equal("Call Alice", Assert.Single(request.Messages, m => m.Role == LlmRole.User).Content);
            Assert.DoesNotContain(request.Messages, m => m.Content?.Contains("Private", StringComparison.Ordinal) == true);
            return Task.FromResult(new LlmCompletionResponse(
                """{"items":["Call Alice","call alice"],"actions":[{"type":"Archive"}]}""", [], "mock"));
        });
        var agent = new TaskPlanningAgent(mock, new TodoReadTools(repo), new ActionPlanValidator(repo));
        var result = await agent.PlanNoteAsync(task, "Call Alice");
        Assert.True(result.Succeeded);
        var action = Assert.Single(result.Plan!.Actions);
        Assert.Equal(ProposedActionType.SplitSubtasks, action.Type);
        Assert.Equal(task.Id, action.TargetTaskId);
        Assert.Equal("Call Alice", Assert.Single(action.SubTaskTitles!));
        Assert.Empty((await repo.GetByIdAsync(task.Id))!.SubTasks);
    }

    [Theory]
    [InlineData("not JSON")]
    [InlineData("""{"items":[5]}""")]
    [InlineData("""{"actions":[{"type":"Archive"}]}""")]
    public async Task PlanNote_ShouldRejectInvalidResponses(string content)
    {
        using var repo = new SqliteTodoRepository("Data Source=:memory:");
        await repo.InitializeAsync();
        var task = TodoItem.Create("Test", Now);
        await repo.AddAsync(task);
        var mock = new ScriptedLlmClient(_ => Task.FromResult(new LlmCompletionResponse(content, [], "mock")));
        var agent = new TaskPlanningAgent(mock, new TodoReadTools(repo), new ActionPlanValidator(repo));
        var result = await agent.PlanNoteAsync(task, "Call Alice");
        Assert.False(result.Succeeded);
        Assert.Null(result.Plan);
    }

    [Fact]
    public async Task PlanNote_WhenLlmWrapsJsonInMarkdownCodeFence_ShouldStripFenceAndSucceed()
    {
        using var repo = new SqliteTodoRepository("Data Source=:memory:");
        await repo.InitializeAsync();
        var task = TodoItem.Create("Release checklist", Now, notes: "Check build\nUpload release");
        await repo.AddAsync(task);

        var fenced = """
            ```json
            {"items":["Check build","Upload release"]}
            ```
            """;
        var mock = new ScriptedLlmClient(req =>
        {
            Assert.True(req.ResponseFormatJsonObject);
            return Task.FromResult(new LlmCompletionResponse(fenced, [], "mock"));
        });
        var agent = new TaskPlanningAgent(mock, new TodoReadTools(repo), new ActionPlanValidator(repo));

        var result = await agent.PlanNoteAsync(task, "Check build\nUpload release");

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.NotNull(result.Plan);
        Assert.Equal(2, result.Plan.Actions.Count);
    }

    [Fact]
    public async Task PlanAsync_WhenLlmThrowsJsonException_ShouldCaptureInTraceAndFailGracefully()
    {
        using var repo = new SqliteTodoRepository("Data Source=:memory:");
        await repo.InitializeAsync();

        var brokenGatewayLlm = new ScriptedLlmClient(
            _ => Task.FromException<LlmCompletionResponse>(new System.Text.Json.JsonException("Unexpected '<' in HTML gateway error.")));

        var agent = new TaskPlanningAgent(
            brokenGatewayLlm,
            new TodoReadTools(repo),
            new ActionPlanValidator(repo));

        var result = await agent.PlanAsync("Organize tasks");

        Assert.False(result.Succeeded);
        Assert.Null(result.Plan);
        Assert.Contains(result.Trace.Steps, s => s.Kind == AgentTraceStepKind.Error && s.Name == nameof(System.Text.Json.JsonException));
    }

    [Fact]
    public async Task PlanAsync_WhenFirstRoundHasExactUsageAndSecondRoundEstimates_ShouldMarkTokensAsEstimated()
    {
        using var repo = new SqliteTodoRepository("Data Source=:memory:");
        await repo.InitializeAsync();

        var mock = new ScriptedLlmClient(
            _ => Task.FromResult(new LlmCompletionResponse(
                null,
                [new LlmToolCall("c1", "get_workload_summary", "{}")],
                "mock-model",
                Usage: new LlmUsage(100, 20, IsEstimated: false))),
            _ => Task.FromResult(new LlmCompletionResponse(
                """{"summary":"Done","actions":[]}""",
                [],
                "mock-model",
                Usage: null))); // Missing usage -> falls back to estimation

        var agent = new TaskPlanningAgent(mock, new TodoReadTools(repo), new ActionPlanValidator(repo));
        var result = await agent.PlanAsync("Check workload");

        Assert.True(result.Succeeded);
        Assert.True(result.Trace.TokensAreEstimated);
    }

    [Fact]
    public async Task PlanAsync_ShouldEnforceTokenBudgetAndCapToolCallsPerRound()
    {
        using var repo = new SqliteTodoRepository("Data Source=:memory:");
        await repo.InitializeAsync();

        // 1. Per-round tool call cap (MaxToolCallsPerRound = 2, LLM requests 4)
        var toolMock = new ScriptedLlmClient(
            _ => Task.FromResult(new LlmCompletionResponse(
                null,
                [
                    new LlmToolCall("t1", "get_workload_summary", "{}"),
                    new LlmToolCall("t2", "list_overdue_tasks", "{}"),
                    new LlmToolCall("t3", "search_tasks", "{\"query\":\"\"}"),
                    new LlmToolCall("t4", "list_team_members", "{}"),
                ],
                "mock-model")),
            _ => Task.FromResult(new LlmCompletionResponse("""{"summary":"Capped ok","actions":[]}""", [], "mock-model")));

        var cappedAgent = new TaskPlanningAgent(
            toolMock,
            new TodoReadTools(repo),
            new ActionPlanValidator(repo),
            options: new TaskPlanningAgentOptions(MaxToolCallsPerRound: 2));

        var cappedResult = await cappedAgent.PlanAsync("Inspect everything");
        Assert.True(cappedResult.Succeeded);
        Assert.Equal(2, cappedResult.Trace.Steps.Count(s => s.Kind == AgentTraceStepKind.ToolCall && s.Succeeded));
        Assert.Equal(2, cappedResult.Trace.Steps.Count(s => s.Kind == AgentTraceStepKind.ToolCall && !s.Succeeded));

        // 2. Global token budget circuit breaker
        var heavyMock = new ScriptedLlmClient(
            _ => Task.FromResult(new LlmCompletionResponse(
                null,
                [new LlmToolCall("h1", "get_workload_summary", "{}")],
                "mock-model",
                Usage: new LlmUsage(400, 300, IsEstimated: false))),
            _ => Task.FromResult(new LlmCompletionResponse("""{"summary":"Should not reach","actions":[]}""", [], "mock-model")));

        var budgetAgent = new TaskPlanningAgent(
            heavyMock,
            new TodoReadTools(repo),
            new ActionPlanValidator(repo),
            options: new TaskPlanningAgentOptions(MaxTotalTokens: 600));

        var budgetResult = await budgetAgent.PlanAsync("Heavy run");
        Assert.False(budgetResult.Succeeded);
        Assert.Contains("token budget", budgetResult.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class ScriptedLlmClient(params Func<LlmCompletionRequest, Task<LlmCompletionResponse>>[] handlers)
        : ILlmClient
    {
        private int _index;

        public string ModeName => "Test Mock";

        public string ModelName => "mock-model";

        public Task<LlmCompletionResponse> CompleteAsync(
            LlmCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            var handler = handlers[Math.Min(_index++, handlers.Length - 1)];
            return handler(request);
        }
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }
}
