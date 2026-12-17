using TodoAgent.Domain.Agent;
using TodoAgent.Domain.Models;
using TodoAgent.Domain.Undo;
using TodoAgent.Domain.Validation;
using TodoAgent.Infrastructure.Persistence;

namespace TodoAgent.Tests.Infrastructure;

public sealed class SqliteTodoRepositoryTests
{
    private static readonly DateOnly Today = new(2026, 12, 16);
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task CrudAndSubTasks_ShouldPersistRoundTrip()
    {
        using var repo = new SqliteTodoRepository("Data Source=:memory:");
        await repo.InitializeAsync();

        var item = TodoItem.Create(
            title: "Build Avalonia Desktop UI",
            now: Now,
            notes: "Support light/dark themes and keyboard shortcuts.",
            priority: TodoPriority.High,
            dueDate: Today.AddDays(1),
            tags: ["ui", "avalonia"],
            subTaskTitles: ["Sidebar navigation", "Diff card"]);

        await repo.AddAsync(item);

        var loaded = await repo.GetByIdAsync(item.Id);
        Assert.NotNull(loaded);
        Assert.Equal("Build Avalonia Desktop UI", loaded.Title);
        Assert.Equal(TodoPriority.High, loaded.Priority);
        Assert.Equal(["ui", "avalonia"], loaded.Tags);
        Assert.Equal(2, loaded.SubTasks.Count);

        loaded.ToggleSubTask(loaded.SubTasks[0].Id, Now.AddMinutes(5));
        loaded.UpdateDetails(Now.AddMinutes(5), priority: TodoPriority.Urgent);
        await repo.UpdateAsync(loaded);

        var updated = await repo.GetByIdAsync(item.Id);
        Assert.NotNull(updated);
        Assert.Equal(TodoPriority.Urgent, updated.Priority);
        Assert.True(updated.SubTasks[0].IsCompleted);
        Assert.False(updated.SubTasks[1].IsCompleted);

        var deleted = await repo.DeleteAsync(item.Id);
        Assert.NotNull(deleted);
        Assert.Equal(item.Id, deleted.Id);
        Assert.Null(await repo.GetByIdAsync(item.Id));
    }

    [Fact]
    public async Task Fts5Search_ShouldMatchEnglishCjkShortFallbackAndStaySyncedOnUpdateDelete()
    {
        using var repo = new SqliteTodoRepository("Data Source=:memory:");
        await repo.InitializeAsync();

        var cjkTask = TodoItem.Create(
            title: "提交本周研发周报与架构复盘",
            now: Now,
            notes: "整理 SQLite FTS5 全文检索性能基准数据",
            tags: ["weekly", "sqlite"]);

        var aiTask = TodoItem.Create(
            title: "Design AI planning validator",
            now: Now,
            notes: "Block hallucinated IDs before write",
            tags: ["agent"]);

        await repo.AddAsync(cjkTask);
        await repo.AddAsync(aiTask);

        // FTS5 trigram match (>= 3 chars) for English and Chinese.
        var ftsEnglish = await repo.SearchAsync("validator");
        Assert.Single(ftsEnglish);
        Assert.Equal(aiTask.Id, ftsEnglish[0].Id);

        var ftsCjk = await repo.SearchAsync("研发周报");
        Assert.Single(ftsCjk);
        Assert.Equal(cjkTask.Id, ftsCjk[0].Id);

        // Short 2-char tokens fall back smoothly to LIKE substring matching.
        var shortCjk = await repo.SearchAsync("周报");
        Assert.Single(shortCjk);
        Assert.Equal(cjkTask.Id, shortCjk[0].Id);

        var shortEnglish = await repo.SearchAsync("AI");
        Assert.Single(shortEnglish);
        Assert.Equal(aiTask.Id, shortEnglish[0].Id);

        // Update trigger keeps FTS5 index synchronized.
        cjkTask.UpdateDetails(Now.AddMinutes(10), title: "完成熊本大学论文中期汇报");
        await repo.UpdateAsync(cjkTask);

        Assert.Empty(await repo.SearchAsync("研发周报"));
        var updatedHit = await repo.SearchAsync("熊本大学");
        Assert.Single(updatedHit);
        Assert.Equal(cjkTask.Id, updatedHit[0].Id);

        // Delete trigger removes item from FTS5 index.
        await repo.DeleteAsync(cjkTask.Id);
        Assert.Empty(await repo.SearchAsync("熊本大学"));
    }

    [Fact]
    public async Task QueryAndWorkloadSummary_ShouldFilterAllSmartViewsAccurately()
    {
        using var repo = new SqliteTodoRepository("Data Source=:memory:");
        await repo.InitializeAsync();

        var seeded = await SampleDataSeeder.SeedIfEmptyAsync(repo, Today, Now);
        Assert.True(seeded);
        Assert.False(await SampleDataSeeder.SeedIfEmptyAsync(repo, Today, Now));

        var inbox = await repo.QueryAsync(new TodoQuery(TodoViewFilter.Inbox), Today);
        var today = await repo.QueryAsync(new TodoQuery(TodoViewFilter.Today), Today);
        var overdue = await repo.QueryAsync(new TodoQuery(TodoViewFilter.Overdue), Today);
        var completed = await repo.QueryAsync(new TodoQuery(TodoViewFilter.Completed), Today);
        var summary = await repo.GetWorkloadSummaryAsync(Today);

        Assert.Equal(5, inbox.Count);
        Assert.Single(today);
        Assert.Equal(2, overdue.Count);
        Assert.Single(completed);

        Assert.Equal(5, summary.TotalActiveCount);
        Assert.Equal(1, summary.DueTodayCount);
        Assert.Equal(2, summary.OverdueCount);
        Assert.Equal(1, summary.CompletedCount);
        Assert.Equal(3, summary.HighOrUrgentActiveCount);
    }

    [Fact]
    public async Task ApplyPlanAndUndoRestore_ShouldBeAtomicAndReversible()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"todoagent-test-{Guid.NewGuid():N}.db");
        try
        {
            using var repo = SqliteTodoRepository.FromDatabasePath(dbPath);
            await repo.InitializeAsync();

            var existing = TodoItem.Create(
                title: "Prepare demo deck",
                now: Now.AddDays(-1),
                priority: TodoPriority.Medium,
                dueDate: Today.AddDays(-1));
            await repo.AddAsync(existing);

            var createAction = new ProposedAction
            {
                Type = ProposedActionType.Create,
                Title = "Run clean-clone CI smoke check",
                Priority = TodoPriority.High,
                DueDate = Today,
                Rationale = "Ensure clean build before submission.",
            };

            var updateAction = new ProposedAction
            {
                Type = ProposedActionType.Update,
                TargetTaskId = existing.Id,
                ExpectedUpdatedAt = existing.UpdatedAt,
                Priority = TodoPriority.Urgent,
                DueDate = Today,
                Rationale = "Reschedule overdue deck to today.",
            };

            var splitAction = new ProposedAction
            {
                Type = ProposedActionType.SplitSubtasks,
                TargetTaskId = existing.Id,
                ExpectedUpdatedAt = existing.UpdatedAt,
                SubTaskTitles = ["Draft architecture slide", "Record 60s walkthrough"],
                Rationale = "Break down into concrete steps.",
            };

            var skippedArchiveAction = new ProposedAction
            {
                Type = ProposedActionType.Archive,
                TargetTaskId = existing.Id,
                Rationale = "Unchecked by user in Diff card.",
            };

            var plan = new AgentActionPlan(
                Guid.NewGuid(),
                "Replan overdue work",
                [createAction, updateAction, splitAction, skippedArchiveAction],
                Now);

            var selectedIds = new HashSet<Guid> { createAction.ActionId, updateAction.ActionId, splitAction.ActionId };
            var applyResult = await repo.ApplyPlanAsync(plan, selectedIds, Now.AddMinutes(1));

            Assert.Equal(3, applyResult.AppliedCount);
            Assert.Single(applyResult.UndoBatch.CreatedTaskIds);
            Assert.Single(applyResult.UndoBatch.PreviousStates);

            var afterExisting = await repo.GetByIdAsync(existing.Id);
            Assert.NotNull(afterExisting);
            Assert.Equal(TodoPriority.Urgent, afterExisting.Priority);
            Assert.Equal(Today, afterExisting.DueDate);
            Assert.Equal(TodoStatus.Pending, afterExisting.Status);
            Assert.Equal(2, afterExisting.SubTasks.Count);

            var createdTask = await repo.GetByIdAsync(applyResult.UndoBatch.CreatedTaskIds[0]);
            Assert.NotNull(createdTask);

            // Undo the entire AI batch in one transaction.
            await repo.RestoreUndoBatchAsync(applyResult.UndoBatch);

            Assert.Null(await repo.GetByIdAsync(applyResult.UndoBatch.CreatedTaskIds[0]));
            var restoredExisting = await repo.GetByIdAsync(existing.Id);
            Assert.NotNull(restoredExisting);
            Assert.Equal(TodoPriority.Medium, restoredExisting.Priority);
            Assert.Equal(Today.AddDays(-1), restoredExisting.DueDate);
            Assert.Empty(restoredExisting.SubTasks);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath))
            {
                File.Delete(dbPath);
            }
        }
    }

    [Fact]
    public async Task ApplyPlan_WhenAnyActionFails_ShouldRollbackEntireTransaction()
    {
        using var repo = new SqliteTodoRepository("Data Source=:memory:");
        await repo.InitializeAsync();

        var existing = TodoItem.Create("Original title", Now);
        await repo.AddAsync(existing);

        // Action 1 succeeds (Create), Action 2 fails (non-existent ID) -> whole transaction must roll back.
        var failingPlan = new AgentActionPlan(
            Guid.NewGuid(),
            "Partially invalid plan",
            [
                new ProposedAction
                {
                    Type = ProposedActionType.Create,
                    Title = "Must be rolled back",
                    Priority = TodoPriority.High,
                },
                new ProposedAction
                {
                    Type = ProposedActionType.Complete,
                    TargetTaskId = Guid.NewGuid(),
                },
            ],
            Now);

        var ex = await Assert.ThrowsAsync<DomainException>(() =>
            repo.ApplyPlanAsync(failingPlan, selectedActionIds: null, Now.AddMinutes(1)));
        Assert.Equal("TASK_NOT_FOUND", ex.Code);

        var allTasks = await repo.QueryAsync(new TodoQuery(TodoViewFilter.All), Today);
        Assert.Single(allTasks);
        Assert.Equal(existing.Id, allTasks[0].Id);

        // Stale ExpectedUpdatedAt must also roll back cleanly.
        var stalePlan = new AgentActionPlan(
            Guid.NewGuid(),
            "Stale plan",
            [
                new ProposedAction
                {
                    Type = ProposedActionType.Create,
                    Title = "Must also roll back",
                },
                new ProposedAction
                {
                    Type = ProposedActionType.Update,
                    TargetTaskId = existing.Id,
                    ExpectedUpdatedAt = existing.UpdatedAt.AddMinutes(-5),
                    Title = "Stale overwrite",
                },
            ],
            Now);

        var staleEx = await Assert.ThrowsAsync<DomainException>(() =>
            repo.ApplyPlanAsync(stalePlan, selectedActionIds: null, Now.AddMinutes(2)));
        Assert.Equal("STALE_TASK_CONFLICT", staleEx.Code);

        var remaining = await repo.QueryAsync(new TodoQuery(TodoViewFilter.All), Today);
        Assert.Single(remaining);
        Assert.Equal("Original title", remaining[0].Title);
    }

    [Fact]
    public async Task RestoreUndoBatch_ForDeletedTask_ShouldRecreateTaskAndSubTasks()
    {
        using var repo = new SqliteTodoRepository("Data Source=:memory:");
        await repo.InitializeAsync();

        var item = TodoItem.Create("Restore me", Now, subTaskTitles: ["Keep subtask"]);
        await repo.AddAsync(item);

        var deleted = await repo.DeleteAsync(item.Id);
        Assert.NotNull(deleted);
        Assert.Null(await repo.GetByIdAsync(item.Id));

        await repo.RestoreUndoBatchAsync(UndoBatch.ForDeletedTask(deleted, Now.AddMinutes(1)));

        var restored = await repo.GetByIdAsync(item.Id);
        Assert.NotNull(restored);
        Assert.Equal("Restore me", restored.Title);
        Assert.Single(restored.SubTasks);
        Assert.Equal("Keep subtask", restored.SubTasks[0].Title);
    }

    [Fact]
    public async Task ApplySyncSnapshotAsync_ShouldCommitAllChangesAtomicallyInSingleTransaction()
    {
        using var repo = new SqliteTodoRepository("Data Source=:memory:");
        await repo.InitializeAsync();

        var existingToDelete = TodoItem.Create("Old delegated task", Now);
        await repo.AddAsync(existingToDelete);

        var member = TodoAgent.Domain.Team.TeamMember.Create("成员A", TodoAgent.Domain.Team.TeamRole.Member, Now, ["SQLite"]);
        var newTask = TodoItem.Create("Synced task", Now, assigneeId: member.Id, assigneeName: member.Name);

        await repo.ApplySyncSnapshotAsync([member], [newTask], [existingToDelete.Id]);

        Assert.Null(await repo.GetByIdAsync(existingToDelete.Id));
        Assert.NotNull(await repo.GetByIdAsync(newTask.Id));
        Assert.NotNull(await repo.GetTeamMemberByIdAsync(member.Id));
    }

    [Fact]
    public async Task CancelledTransaction_ShouldRollbackCleanlyWithoutLeavingConnectionInBrokenState()
    {
        using var repo = new SqliteTodoRepository("Data Source=:memory:");
        await repo.InitializeAsync();

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var item = TodoItem.Create("Should not persist", Now);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => repo.AddAsync(item, cts.Token));

        // Repository connection must remain clean and usable after cancelled operation.
        Assert.Empty(await repo.ListAllTasksAsync());
        var followUp = TodoItem.Create("Subsequent valid task", Now);
        await repo.AddAsync(followUp);
        Assert.Single(await repo.ListAllTasksAsync());
    }
}
