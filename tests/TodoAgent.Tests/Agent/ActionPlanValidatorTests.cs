using TodoAgent.Agent.Validation;
using TodoAgent.Domain.Agent;
using TodoAgent.Domain.Models;
using TodoAgent.Infrastructure.Persistence;

namespace TodoAgent.Tests.Agent;

public sealed class ActionPlanValidatorTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ValidateAsync_ShouldBlockMalformedJson()
    {
        using var repo = new SqliteTodoRepository("Data Source=:memory:");
        await repo.InitializeAsync();
        var validator = new ActionPlanValidator(repo);

        var result = await validator.ValidateAsync("{ summary: broken json");

        Assert.False(result.IsValid);
        Assert.Null(result.Plan);
        Assert.Contains(result.Errors, e => e.Contains("Invalid JSON", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ValidateAsync_ShouldBlockHallucinatedTaskIdAndIllegalDate()
    {
        using var repo = new SqliteTodoRepository("Data Source=:memory:");
        await repo.InitializeAsync();
        var validator = new ActionPlanValidator(repo);

        var fakeId = Guid.NewGuid();
        var json = $$"""
            {
              "summary": "Hallucinated plan",
              "actions": [
                {
                  "type": "Update",
                  "targetTaskId": "{{fakeId}}",
                  "dueDate": "1990-01-01",
                  "rationale": "Bad date and fake id"
                }
              ]
            }
            """;

        var result = await validator.ValidateAsync(json);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("2000", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ValidateAsync_ShouldBlockNonExistentTaskIdAgainstDatabase()
    {
        using var repo = new SqliteTodoRepository("Data Source=:memory:");
        await repo.InitializeAsync();
        var validator = new ActionPlanValidator(repo);

        var fakeId = Guid.NewGuid();
        var json = $$"""
            {
              "summary": "Complete fake task",
              "actions": [
                {
                  "type": "Complete",
                  "targetTaskId": "{{fakeId}}",
                  "rationale": "Hallucinated ID"
                }
              ]
            }
            """;

        var result = await validator.ValidateAsync(json);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("does not exist", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ValidateAsync_ShouldBlockExcessiveBatchAndBulkArchive()
    {
        using var repo = new SqliteTodoRepository("Data Source=:memory:");
        await repo.InitializeAsync();

        var tasks = new List<TodoItem>();
        for (var i = 0; i < 6; i++)
        {
            var t = TodoItem.Create($"Task {i}", Now);
            await repo.AddAsync(t);
            tasks.Add(t);
        }

        var validator = new ActionPlanValidator(repo, new ActionPlanGuardOptions(MaxActionsPerPlan: 10, MaxArchiveActionsPerPlan: 5));

        // 6 Archive actions exceeds MaxArchiveActionsPerPlan (5).
        var archiveItems = string.Join(",", tasks.Select(t =>
            $$"""{"type":"Archive","targetTaskId":"{{t.Id}}","rationale":"Bulk archive"}"""));
        var archiveJson = $$"""{"summary":"Archive everything","actions":[{{archiveItems}}]}""";

        var archiveResult = await validator.ValidateAsync(archiveJson);
        Assert.False(archiveResult.IsValid);
        Assert.Contains(archiveResult.Errors, e => e.Contains("Archive actions", StringComparison.OrdinalIgnoreCase));

        // 11 Create actions exceeds MaxActionsPerPlan (10).
        var elevenCreates = string.Join(",", Enumerable.Range(1, 11).Select(i =>
            $$"""{"type":"Create","title":"Item {{i}}"}"""));
        var bulkResult = await validator.ValidateAsync($$"""{"summary":"Too many","actions":[{{elevenCreates}}]}""");
        Assert.False(bulkResult.IsValid);
        Assert.Contains(bulkResult.Errors, e => e.Contains("safety limit", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ValidateAsync_ShouldBlockNoOpUpdateAndInvalidCompletedTransition()
    {
        using var repo = new SqliteTodoRepository("Data Source=:memory:");
        await repo.InitializeAsync();

        var active = TodoItem.Create("Active task", Now);
        var archived = TodoItem.Create("Archived task", Now);
        archived.Archive(Now.AddMinutes(1));
        await repo.AddAsync(active);
        await repo.AddAsync(archived);

        var validator = new ActionPlanValidator(repo);

        var json = $$"""
            {
              "summary": "No-op and invalid transition",
              "actions": [
                { "type": "Update", "targetTaskId": "{{active.Id}}" },
                { "type": "Complete", "targetTaskId": "{{archived.Id}}" }
              ]
            }
            """;

        var result = await validator.ValidateAsync(json);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("modify at least one field", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(result.Errors, e => e.Contains("cannot transition", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ValidateAsync_ShouldStripMarkdownFenceAndEnrichLiveSnapshot()
    {
        using var repo = new SqliteTodoRepository("Data Source=:memory:");
        await repo.InitializeAsync();

        var existing = TodoItem.Create("Write architecture ADR", Now);
        await repo.AddAsync(existing);

        var validator = new ActionPlanValidator(repo);
        var fenced = $$"""
            ```json
            {
              "summary": "Prioritize ADR",
              "actions": [
                {
                  "type": "Update",
                  "targetTaskId": "{{existing.Id}}",
                  "priority": "Urgent",
                  "dueDate": "2026-12-17",
                  "rationale": "Critical before review"
                }
              ]
            }
            ```
            """;

        var result = await validator.ValidateAsync(fenced);

        Assert.True(result.IsValid);
        Assert.NotNull(result.Plan);
        var action = Assert.Single(result.Plan.Actions);
        Assert.Equal(ProposedActionType.Update, action.Type);
        Assert.Equal("Write architecture ADR", action.TargetTaskTitleSnapshot);
        Assert.Equal(existing.UpdatedAt, action.ExpectedUpdatedAt);
    }
}
