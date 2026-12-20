using Microsoft.Data.Sqlite;
using TodoAgent.Domain.Agent;
using TodoAgent.Domain.Models;
using TodoAgent.Domain.Undo;
using TodoAgent.Domain.Validation;
using TodoAgent.Infrastructure.Persistence;
using TodoAgent.Infrastructure.Sync;

namespace TodoAgent.Tests.Infrastructure;

public sealed class SqliteTodoRepositoryTests
{
    private static readonly DateOnly Today = new(2026, 12, 16);
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ChecklistAndConfirmation_ShouldSurviveReopenUndoAndSync()
    {
        using var db = new TestDatabase();
        var task = TodoItem.Create("计划", Now, dueDate: Today.AddDays(1), subTaskTitles: ["准备", "汇报"]);
        task.SetSequentialChecklist(true, Now);
        task.ConfirmInbox(Today, Now);
        using (var repo = db.Open())
        {
            await repo.InitializeAsync();
            await repo.AddAsync(task);
            await repo.SaveUndoHistoryAsync([UndoBatch.ForDeletedTask(task, Now)], []);
        }

        using var reopened = db.Open();
        await reopened.InitializeAsync();
        var (undo, _) = await reopened.LoadUndoHistoryAsync();
        var snapshot = Assert.Single(Assert.Single(undo).PreviousStates);
        Assert.True(snapshot.SequentialChecklist);
        Assert.True(snapshot.InboxConfirmed);
        Assert.Throws<DomainException>(() => snapshot.ToggleSubTask(snapshot.SubTasks[1].Id, Now));

        var fromPeer = TeamSyncMapper.FromDto(TeamSyncMapper.ToDto(snapshot));
        Assert.True(fromPeer.SequentialChecklist);
        Assert.False(fromPeer.InboxConfirmed);
        await reopened.ApplySyncSnapshotAsync([], [fromPeer], []);
        Assert.Empty(await reopened.QueryAsync(new TodoQuery(TodoViewFilter.Inbox), Today));
        var saved = Assert.Single(await reopened.QueryAsync(new TodoQuery(TodoViewFilter.Future), Today));
        Assert.True(saved.InboxConfirmed);
        Assert.True(saved.SequentialChecklist);
        saved.UpdateDetails(Now.AddDays(1), clearDueDate: true);
        await reopened.UpdateAsync(saved);
        Assert.Single(await reopened.QueryAsync(new TodoQuery(TodoViewFilter.Inbox), Today));
    }

    [Fact]
    public async Task UnversionedDatabase_ShouldPreserveTasksAndSupportNewNotesAndChecklistEdits()
    {
        var connectionString = $"Data Source={Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False";
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE todo_items (
                id TEXT PRIMARY KEY, title TEXT NOT NULL, notes TEXT NOT NULL DEFAULT '',
                status INTEGER NOT NULL, priority INTEGER NOT NULL, due_date TEXT,
                tags_json TEXT NOT NULL, tags_text TEXT NOT NULL,
                created_at TEXT NOT NULL, updated_at TEXT NOT NULL, completed_at TEXT,
                assignee_id TEXT, assignee_name TEXT, assigned_by_id TEXT, assigned_by_name TEXT
            );
            CREATE TABLE todo_subtasks (
                id TEXT PRIMARY KEY, task_id TEXT, title TEXT, is_completed INTEGER, sort_order INTEGER
            );
            INSERT INTO todo_items (id, title, status, priority, tags_json, tags_text, created_at, updated_at)
            VALUES ('11111111-1111-1111-1111-111111111111', '旧版周报', 0, 1, '["work"]', 'work',
                    '2026-12-16T12:00:00Z', '2026-12-16T12:00:00Z');
            INSERT INTO todo_subtasks SELECT '22222222-2222-2222-2222-222222222222', id, '复核', 0, 0 FROM todo_items;
            """;
        await command.ExecuteNonQueryAsync();

        using var repo = new SqliteTodoRepository(connectionString);
        await repo.InitializeAsync();
        var oldTask = Assert.Single(await repo.ListAllTasksAsync());
        Assert.Equal("旧版周报", oldTask.Title);
        Assert.Equal(oldTask.Id, Assert.Single(await repo.SearchAsync("旧版周报")).Id);
        Assert.Equal(oldTask.Id, Assert.Single(await repo.SearchAsync("周报")).Id);
        command.CommandText = "SELECT title_key FROM todo_items";
        Assert.Equal("旧版周报", await command.ExecuteScalarAsync());

        oldTask.ToggleSubTask(Assert.Single(oldTask.SubTasks).Id, Now.AddMinutes(1));
        await repo.UpdateAsync(oldTask);
        var note = TodoItem.Create("新建便签", Now);
        await repo.AddAsync(note);

        await repo.InitializeAsync();
        Assert.True(Assert.Single((await repo.GetByIdAsync(oldTask.Id))!.SubTasks).IsCompleted);
        Assert.Equal(note.Title, (await repo.GetByIdAsync(note.Id))!.Title);
    }

    [Fact]
    public async Task FutureView_ShouldOnlyCountActiveFutureTasksAndSortByDateBeforePriority()
    {
        using var repo = new SqliteTodoRepository("Data Source=:memory:");
        await repo.InitializeAsync();
        var later = TodoItem.Create("later", Now, priority: TodoPriority.Urgent, dueDate: Today.AddDays(3));
        var next = TodoItem.Create("tomorrow", Now, priority: TodoPriority.Low, dueDate: Today.AddDays(1));
        var done = TodoItem.Create("done", Now, dueDate: Today.AddDays(1));
        done.Complete(Now);
        foreach (var item in new[] { later, next, done, TodoItem.Create("today", Now, dueDate: Today), TodoItem.Create("undated", Now) })
        {
            await repo.AddAsync(item);
        }

        var future = await repo.QueryAsync(new TodoQuery(TodoViewFilter.Future), Today);
        Assert.Equal(new[] { next.Id, later.Id }, future.Select(item => item.Id));
        Assert.All(future, item => Assert.True(item.MatchesView(TodoViewFilter.Future, Today)));
        Assert.Equal(future.Count, (await repo.GetWorkloadSummaryAsync(Today)).FutureCount);
        Assert.Single(await repo.QueryAsync(new TodoQuery(TodoViewFilter.Future, searchText: "later"), Today));
    }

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

    [Fact]
    public async Task ConcurrentFileBackedWrites_WithWalAndBeginImmediate_ShouldNeverThrowSqliteBusy()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"todoagent-wal-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "concurrent.db");

        try
        {
            using var repo = SqliteTodoRepository.FromDatabasePath(dbPath);
            await repo.InitializeAsync();

            var writes = Enumerable.Range(1, 16).Select(i =>
                repo.AddAsync(TodoItem.Create($"Concurrent Task {i}", Now.AddSeconds(i))));
            await Task.WhenAll(writes);

            var all = await repo.ListAllTasksAsync();
            Assert.Equal(16, all.Count);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task TeamMemberRenameTrigger_ShouldKeepTodoAssigneeNameSynchronized()
    {
        using var repo = new SqliteTodoRepository("Data Source=:memory:");
        await repo.InitializeAsync();

        var member = TodoAgent.Domain.Team.TeamMember.Create("旧名字", TodoAgent.Domain.Team.TeamRole.Member, Now);
        await repo.UpsertTeamMemberAsync(member);

        var task = TodoItem.Create("指派任务", Now, assigneeId: member.Id, assigneeName: member.Name);
        await repo.AddAsync(task);

        member.UpdateProfile("新名字", TodoAgent.Domain.Team.TeamRole.Member, ["SQLite"], isActive: true);
        await repo.UpsertTeamMemberAsync(member);

        var reloaded = (await repo.GetByIdAsync(task.Id))!;
        Assert.Equal("新名字", reloaded.AssigneeName);
    }

    [Fact]
    public async Task UndoService_ShouldDetectConflictOnNewerModification_SupportRedo_AndPersistAcrossRestarts()
    {
        using var repo = new SqliteTodoRepository("Data Source=:memory:");
        await repo.InitializeAsync();

        var task = TodoItem.Create("原始任务", Now);
        await repo.AddAsync(task);

        var plan = new AgentActionPlan(
            Guid.NewGuid(),
            "Update title",
            [
                new ProposedAction
                {
                    Type = ProposedActionType.Update,
                    TargetTaskId = task.Id,
                    Title = "计划修改后标题",
                    ExpectedUpdatedAt = task.UpdatedAt,
                },
            ],
            Now);

        var applied = await repo.ApplyPlanAsync(plan, selectedActionIds: null, Now.AddMinutes(1));
        using var undo1 = new UndoService(repo);
        undo1.Push(applied.UndoBatch);

        // Wait briefly for best-effort persistence, then verify Undo + Redo works cleanly.
        Assert.True(undo1.CanUndo);
        Assert.False(undo1.CanRedo);

        await undo1.UndoLatestAsync();
        Assert.Equal("原始任务", (await repo.GetByIdAsync(task.Id))!.Title);
        Assert.True(undo1.CanRedo);

        await undo1.RedoLatestAsync();
        Assert.Equal("计划修改后标题", (await repo.GetByIdAsync(task.Id))!.Title);
        Assert.True(undo1.CanUndo);

        // Reload persisted Undo stack into a fresh UndoService instance (simulating restart).
        using var undo2 = new UndoService(repo);
        await undo2.LoadPersistedHistoryAsync();
        Assert.True(undo2.CanUndo);

        // Simulate subordinate syncing a newer change -> Undo MUST throw UNDO_CONFLICT instead of clobbering!
        var latestTask = (await repo.GetByIdAsync(task.Id))!;
        latestTask.Complete(Now.AddMinutes(5));
        await repo.UpdateAsync(latestTask);

        var conflict = await Assert.ThrowsAsync<DomainException>(() => undo2.UndoLatestAsync());
        Assert.Equal("UNDO_CONFLICT", conflict.Code);
        Assert.Equal(TodoStatus.Completed, (await repo.GetByIdAsync(task.Id))!.Status);
    }
}
