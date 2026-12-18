using TodoAgent.Agent.Validation;
using TodoAgent.Domain.Models;
using TodoAgent.Infrastructure.Persistence;

namespace TodoAgent.Tests.Infrastructure;

public sealed class ProposalPersistenceTests
{
    [Fact]
    public async Task Create_RejectsExistingTitleAndDuplicatesInOnePlan()
    {
        using var db = new TestDatabase();
        using var repo = db.Open();
        await repo.InitializeAsync();
        var now = DateTimeOffset.UtcNow;
        await repo.AddAsync(TodoItem.Create("现有任务标题", now));
        var validator = new ActionPlanValidator(repo);
        var dupExisting = await validator.ValidateAsync("""{"summary":"dup","actions":[{"type":"Create","title":"现有任务标题"}]}""");
        Assert.False(dupExisting.IsValid);
        Assert.Contains(dupExisting.Errors, e => e.Contains("idempotency", StringComparison.OrdinalIgnoreCase));

        var dupInPlan = await validator.ValidateAsync("""{"summary":"dup2","actions":[{"type":"Create","title":"全新任务"},{"type":"Create","title":"全新任务"}]}""");
        Assert.False(dupInPlan.IsValid);
        Assert.Contains(dupInPlan.Errors, e => e.Contains("Duplicate Create", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ApplyingPendingRun_PreservesSupersededHistory()
    {
        using var db = new TestDatabase();
        using var repo = db.Open();
        await repo.InitializeAsync();
        var now = DateTimeOffset.UtcNow;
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

    [Fact]
    public async Task ApplyRechecksDuplicateAndValidatorRejectsConflictingUpdates()
    {
        using var repo = new SqliteTodoRepository("Data Source=:memory:");
        await repo.InitializeAsync();
        var validator = new ActionPlanValidator(repo);
        var now = DateTimeOffset.UtcNow;
        var initial = await validator.ValidateAsync("""{"summary":"记事","actions":[{"type":"Create","title":"Échéance 房租"}]}""");
        var existing = TodoItem.Create("échéance 房租", now.AddDays(-2));
        await repo.AddAsync(existing);
        for (var i = 0; i < 205; i++)
        {
            await repo.AddAsync(TodoItem.Create($"另一条待办 {i}", now, priority: TodoPriority.Urgent));
        }

        Assert.False((await validator.ValidateAsync("""{"summary":"记事","actions":[{"type":"Create","title":"Échéance 房租"}]}""")).IsValid);
        var duplicate = await Assert.ThrowsAsync<TodoAgent.Domain.Validation.DomainException>(() =>
            repo.ApplyPlanAsync(initial.Plan!, null, now));
        Assert.Equal("DUPLICATE_TASK_TITLE", duplicate.Code);

        var conflict = await validator.ValidateAsync($$"""
            {"summary":"更新","actions":[{"type":"Update","targetTaskId":"{{existing.Id}}",
              "clearDueDate":true,"dueDate":"2026-12-31"}]}
            """);
        Assert.False(conflict.IsValid);
        Assert.Contains(conflict.Errors, error => error.Contains("mutually exclusive", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PersistedProposalAndTaskChangesCommitTogether()
    {
        using var repo = new SqliteTodoRepository("Data Source=:memory:");
        await repo.InitializeAsync();
        var validator = new ActionPlanValidator(repo);
        var result = await validator.ValidateAsync("""{"summary":"记事","actions":[{"type":"Create","title":"确认房屋验收"}]}""");
        var plan = Assert.IsType<TodoAgent.Domain.Agent.AgentActionPlan>(result.Plan);
        var now = DateTimeOffset.UtcNow;
        await repo.SavePendingAgentRunAsync(plan.PlanId, "{}", "{}", now);
        await repo.ApplyPlanAsync(plan, null, now);
        Assert.Null(await repo.LoadLatestPendingAgentRunAsync());
        Assert.Equal("applied", Assert.Single(await repo.ListRecentRunsAsync()).Status);
        var error = await Assert.ThrowsAsync<TodoAgent.Domain.Validation.DomainException>(() => repo.ApplyPlanAsync(plan, null, now));
        Assert.Equal("PLAN_ALREADY_RESOLVED", error.Code);
        Assert.Single(await repo.ListAllTasksAsync());
    }
}
