using TodoAgent.Agent.Llm;
using TodoAgent.Agent.Orchestration;
using TodoAgent.Agent.Speech;
using TodoAgent.Agent.Tools;
using TodoAgent.Agent.Validation;
using TodoAgent.Domain.Agent;
using TodoAgent.Domain.Models;
using TodoAgent.Infrastructure.Persistence;

namespace TodoAgent.Tests.Agent;

public sealed class TeamDelegationPlannerTests
{
    private static readonly DateTimeOffset FixedUtc = new(2026, 12, 17, 6, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task PlanTeamDelegation_InDemoMode_ShouldMatchSkillsBalanceLoadAndStampLeader()
    {
        using var repo = new SqliteTodoRepository("Data Source=:memory:");
        await repo.InitializeAsync();
        await SampleDataSeeder.SeedDefaultTeamIfEmptyAsync(repo, FixedUtc);

        var members = await repo.ListTeamMembersAsync();
        var leader = members.First(m => m.IsLeader);
        var member = members.First(m => !m.IsLeader);

        var fixedTime = new FixedTimeProvider(FixedUtc);
        var agent = new TaskPlanningAgent(
            new DemoLlmClient(fixedTime),
            new TodoReadTools(repo, fixedTime),
            new ActionPlanValidator(repo, timeProvider: fixedTime),
            timeProvider: fixedTime);

        // Subordinate cannot run team delegation.
        var denied = await agent.PlanTeamDelegationAsync("拆分版本任务", member);
        Assert.False(denied.Succeeded);
        Assert.Contains("领导", denied.ErrorMessage, StringComparison.Ordinal);

        // Leader runs workload-aware delegation.
        var result = await agent.PlanTeamDelegationAsync("本周完成 v2.0 正式发布", leader);

        Assert.True(result.Succeeded);
        Assert.NotNull(result.Plan);
        Assert.Equal(3, result.Plan.Actions.Count);
        Assert.Contains(result.Trace.Steps, s => s.Kind == AgentTraceStepKind.ToolCall && s.Name == "get_team_workload");

        Assert.All(result.Plan.Actions, action =>
        {
            Assert.Equal(ProposedActionType.Create, action.Type);
            Assert.NotNull(action.AssigneeId);
            Assert.False(string.IsNullOrWhiteSpace(action.AssigneeNameSnapshot));
            Assert.Equal(leader.Id, action.AssignedById);
            Assert.Equal(leader.Name, action.AssignedByNameSnapshot);
        });

        // Verify skills routed UI -> 陈晓, SQLite -> 王博, AI/Agent -> Kenji.
        Assert.Contains(result.Plan.Actions, a => a.Title!.Contains("前端", StringComparison.Ordinal) && a.AssigneeNameSnapshot == "陈晓");
        Assert.Contains(result.Plan.Actions, a => a.Title!.Contains("数据存储", StringComparison.Ordinal) && a.AssigneeNameSnapshot == "王博");
        Assert.Contains(result.Plan.Actions, a => a.Title!.Contains("AI", StringComparison.Ordinal) && a.AssigneeNameSnapshot == "Kenji");
    }

    [Fact]
    public async Task PlanTeamDelegation_WhenLlmHallucinatesAssigneeId_ShouldBlockAndSelfRepair()
    {
        using var repo = new SqliteTodoRepository("Data Source=:memory:");
        await repo.InitializeAsync();
        await SampleDataSeeder.SeedDefaultTeamIfEmptyAsync(repo, FixedUtc);

        var members = await repo.ListTeamMembersAsync();
        var leader = members.First(m => m.IsLeader);
        var kenji = members.First(m => m.Name == "Kenji");

        var hallucinated = $$"""
            {
              "summary": "Bad assignee id",
              "actions": [
                {
                  "type": "Create",
                  "title": "Build MCP bridge",
                  "assigneeId": "{{Guid.NewGuid()}}",
                  "rationale": "Hallucinated member"
                }
              ]
            }
            """;

        var repaired = $$"""
            {
              "summary": "Repaired delegation",
              "actions": [
                {
                  "type": "Create",
                  "title": "Build MCP bridge",
                  "assigneeId": "{{kenji.Id}}",
                  "priority": "High",
                  "rationale": "Kenji owns AI/MCP"
                }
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
        Assert.Equal(kenji.Id, action.AssigneeId);
        Assert.Equal("Kenji", action.AssigneeNameSnapshot);
        Assert.Equal(leader.Id, action.AssignedById);
    }

    [Fact]
    public async Task MeetingTranscriptPlanner_WithDelegatingLeader_ShouldAutoMatchTeamMembers()
    {
        using var repo = new SqliteTodoRepository("Data Source=:memory:");
        await repo.InitializeAsync();
        await SampleDataSeeder.SeedDefaultTeamIfEmptyAsync(repo, FixedUtc);

        var leader = (await repo.ListTeamMembersAsync()).First(m => m.IsLeader);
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
        Assert.Contains(result.Plan.Actions, a => a.AssigneeNameSnapshot == "王博" && a.AssignedByNameSnapshot == "林总监");
        Assert.Contains(result.Plan.Actions, a => a.AssigneeNameSnapshot == "陈晓" && a.AssignedByNameSnapshot == "林总监");
        Assert.Contains(result.Plan.Actions, a => a.AssigneeNameSnapshot == "Kenji" && a.AssignedByNameSnapshot == "林总监");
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
