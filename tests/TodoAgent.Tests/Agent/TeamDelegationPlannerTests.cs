using TodoAgent.Agent.Llm;
using TodoAgent.Agent.Orchestration;
using TodoAgent.Agent.Speech;
using TodoAgent.Agent.Tools;
using TodoAgent.Agent.Validation;
using TodoAgent.Domain.Agent;
using TodoAgent.Domain.Team;
using TodoAgent.Infrastructure.Persistence;

namespace TodoAgent.Tests.Agent;

public sealed class TeamDelegationPlannerTests
{
    private static readonly DateTimeOffset FixedUtc = new(2026, 12, 17, 6, 0, 0, TimeSpan.Zero);

    private static async Task<(TeamMember Leader, TeamMember UiDev, TeamMember BackendDev, TeamMember AiDev)> SeedCustomTeamAsync(
        SqliteTodoRepository repo)
    {
        var leader = TeamMember.Create("测试领导", TeamRole.Leader, FixedUtc, ["架构", "评审"]);
        var uiDev = TeamMember.Create("成员A", TeamRole.Member, FixedUtc, ["Avalonia", "UI", "前端"]);
        var backendDev = TeamMember.Create("成员B", TeamRole.Member, FixedUtc, ["SQLite", "后端", "性能"]);
        var aiDev = TeamMember.Create("成员C", TeamRole.Member, FixedUtc, ["Agent", "AI", "MCP", "测试"]);

        foreach (var m in new[] { leader, uiDev, backendDev, aiDev })
        {
            await repo.UpsertTeamMemberAsync(m);
        }

        return (leader, uiDev, backendDev, aiDev);
    }

    [Fact]
    public async Task PlanTeamDelegation_InDemoMode_ShouldMatchSkillsBalanceLoadAndStampLeader()
    {
        using var repo = new SqliteTodoRepository("Data Source=:memory:");
        await repo.InitializeAsync();
        var (leader, uiDev, backendDev, aiDev) = await SeedCustomTeamAsync(repo);

        var fixedTime = new FixedTimeProvider(FixedUtc);
        var agent = new TaskPlanningAgent(
            new DemoLlmClient(fixedTime),
            new TodoReadTools(repo, fixedTime),
            new ActionPlanValidator(repo, timeProvider: fixedTime),
            timeProvider: fixedTime);

        var denied = await agent.PlanTeamDelegationAsync("拆分版本任务", uiDev);
        Assert.False(denied.Succeeded);
        Assert.Contains("领导", denied.ErrorMessage, StringComparison.Ordinal);

        var result = await agent.PlanTeamDelegationAsync("本周完成 v2.0 正式发布", leader);

        Assert.True(result.Succeeded);
        Assert.NotNull(result.Plan);
        Assert.Equal(3, result.Plan.Actions.Count);
        Assert.Contains(result.Trace.Steps, s => s.Kind == AgentTraceStepKind.ToolCall && s.Name == "get_team_workload");

        Assert.Contains(result.Plan.Actions, a => a.Title!.Contains("前端", StringComparison.Ordinal) && a.AssigneeId == uiDev.Id);
        Assert.Contains(result.Plan.Actions, a => a.Title!.Contains("数据存储", StringComparison.Ordinal) && a.AssigneeId == backendDev.Id);
        Assert.Contains(result.Plan.Actions, a => a.Title!.Contains("AI", StringComparison.Ordinal) && a.AssigneeId == aiDev.Id);
    }

    [Fact]
    public async Task PlanTeamDelegation_WhenLlmHallucinatesAssigneeId_ShouldBlockAndSelfRepair()
    {
        using var repo = new SqliteTodoRepository("Data Source=:memory:");
        await repo.InitializeAsync();
        var (leader, _, _, aiDev) = await SeedCustomTeamAsync(repo);

        var hallucinated = $$"""
            {
              "summary": "Bad assignee id",
              "actions": [
                { "type": "Create", "title": "Build MCP bridge", "assigneeId": "{{Guid.NewGuid()}}" }
              ]
            }
            """;

        var repaired = $$"""
            {
              "summary": "Repaired delegation",
              "actions": [
                { "type": "Create", "title": "Build MCP bridge", "assigneeId": "{{aiDev.Id}}", "priority": "High" }
              ]
            }
            """;

        var mockLlm = new ScriptedLlmClient(
            _ => Task.FromResult(new LlmCompletionResponse(hallucinated, [], "mock-model")),
            req =>
            {
                Assert.Contains(req.Messages, m => m.Role == LlmRole.User
                    && (m.Content?.Contains("team_members", StringComparison.OrdinalIgnoreCase) ?? false));
                return Task.FromResult(new LlmCompletionResponse(repaired, [], "mock-model"));
            });

        var fixedTime = new FixedTimeProvider(FixedUtc);
        var agent = new TaskPlanningAgent(
            mockLlm,
            new TodoReadTools(repo, fixedTime),
            new ActionPlanValidator(repo, timeProvider: fixedTime),
            timeProvider: fixedTime);

        var result = await agent.PlanTeamDelegationAsync("Delegate MCP prototype", leader);

        Assert.True(result.Succeeded);
        Assert.Equal(1, result.Trace.RetryCount);
        var action = Assert.Single(result.Plan!.Actions);
        Assert.Equal(aiDev.Id, action.AssigneeId);
        Assert.Equal(leader.Id, action.AssignedById);
    }

    [Fact]
    public async Task PlanTeamDelegation_WhenLlmThrowsJsonException_ShouldCaptureInTraceAndFailGracefully()
    {
        using var repo = new SqliteTodoRepository("Data Source=:memory:");
        await repo.InitializeAsync();
        var (leader, _, _, _) = await SeedCustomTeamAsync(repo);

        var brokenLlm = new ScriptedLlmClient(
            _ => Task.FromException<LlmCompletionResponse>(new System.Text.Json.JsonException("Truncated gateway body.")));

        var fixedTime = new FixedTimeProvider(FixedUtc);
        var agent = new TaskPlanningAgent(
            brokenLlm,
            new TodoReadTools(repo, fixedTime),
            new ActionPlanValidator(repo, timeProvider: fixedTime),
            timeProvider: fixedTime);

        var result = await agent.PlanTeamDelegationAsync("拆分本周版本任务", leader);

        Assert.False(result.Succeeded);
        Assert.Null(result.Plan);
        Assert.Contains(result.Trace.Steps, s => s.Kind == AgentTraceStepKind.Error && s.Name == nameof(System.Text.Json.JsonException));
    }

    [Fact]
    public async Task MeetingTranscriptPlanner_WithDelegatingLeader_ShouldAutoMatchTeamMembers()
    {
        using var repo = new SqliteTodoRepository("Data Source=:memory:");
        await repo.InitializeAsync();
        var (leader, uiDev, backendDev, aiDev) = await SeedCustomTeamAsync(repo);

        var fixedTime = new FixedTimeProvider(FixedUtc);
        var agent = new TaskPlanningAgent(
            new DemoLlmClient(fixedTime),
            new TodoReadTools(repo, fixedTime),
            new ActionPlanValidator(repo, timeProvider: fixedTime),
            timeProvider: fixedTime);

        var result = await agent.PlanMeetingTranscriptAsync(
            DemoSpeechToTextService.SampleMeetingTranscript,
            delegatingLeader: leader);

        Assert.True(result.Succeeded);
        Assert.NotNull(result.Plan);
        Assert.Contains(result.Plan.Actions, a => a.AssigneeId == backendDev.Id && a.AssignedById == leader.Id);
        Assert.Contains(result.Plan.Actions, a => a.AssigneeId == uiDev.Id && a.AssignedById == leader.Id);
        Assert.Contains(result.Plan.Actions, a => a.AssigneeId == aiDev.Id && a.AssignedById == leader.Id);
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
