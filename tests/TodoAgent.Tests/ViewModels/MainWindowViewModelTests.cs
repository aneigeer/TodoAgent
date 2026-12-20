using TodoAgent.Agent.Llm;
using TodoAgent.Agent.Orchestration;
using TodoAgent.Agent.Tools;
using TodoAgent.Agent.Validation;
using TodoAgent.Desktop.Services;
using TodoAgent.Desktop.ViewModels;
using TodoAgent.Domain.Models;
using TodoAgent.Domain.Undo;
using TodoAgent.Infrastructure.Persistence;
using TodoAgent.Infrastructure.Settings;

namespace TodoAgent.Tests.ViewModels;

public sealed class MainWindowViewModelTests
{
    private static readonly DateTimeOffset FixedUtc = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task SequentialChecklist_ShouldBlockSkippingAndUnlockOnSuccessOrManualCompletion()
    {
        using var harness = await TestHarness.CreateAsync("第一步的结果");
        var vm = harness.ViewModel;
        var workspace = vm.TaskWorkspace;
        var task = TodoItem.Create("顺序清单", FixedUtc, subTaskTitles: ["收集", "分析", "总结"]);
        await harness.Repository.AddAsync(task);
        await vm.RefreshTasksAsync(task.Id);
        workspace.EditNotes = "未保存的正文";
        Assert.All(workspace.EditSubTasks, s => Assert.False(s.IsLocked));
        await vm.ToggleSequentialChecklistCommand.ExecuteAsync(null);
        var steps = workspace.EditSubTasks;
        Assert.False(steps[0].IsLocked);
        Assert.True(steps[1].IsLocked);
        await vm.ExecuteSubTaskCommand.ExecuteAsync(steps[1]);
        await vm.ToggleSubTaskCommand.ExecuteAsync(steps[1]);
        Assert.Null(steps[1].ExecutionResult);
        Assert.False(steps[1].IsCompleted);
        await vm.ExecuteSubTaskCommand.ExecuteAsync(steps[0]);
        Assert.True(steps[0].IsCompleted);
        Assert.Equal("第一步的结果", steps[0].ExecutionResult);
        Assert.False(steps[1].IsLocked);
        Assert.True(steps[2].IsLocked);
        await vm.ToggleSubTaskCommand.ExecuteAsync(steps[1]);
        Assert.False(steps[2].IsLocked);
        await vm.ToggleSubTaskCommand.ExecuteAsync(steps[0]);
        Assert.True(steps[2].IsLocked);
        Assert.Equal("未保存的正文", workspace.EditNotes);
        Assert.Empty((await harness.Repository.GetByIdAsync(task.Id))!.Notes);
        await vm.ToggleSequentialChecklistCommand.ExecuteAsync(null);
        Assert.All(steps, s => Assert.False(s.IsLocked));
        await vm.ExecuteSubTaskCommand.ExecuteAsync(steps[2]);
        Assert.False(steps[2].IsCompleted);
    }

    [Fact]
    public async Task SequentialChecklist_ShouldNotAdvanceOnEmptyResponse()
    {
        using var harness = await TestHarness.CreateAsync(" ");
        var vm = harness.ViewModel;
        var task = TodoItem.Create("两步", FixedUtc, subTaskTitles: ["甲", "乙"]);
        task.SetSequentialChecklist(true, FixedUtc);
        await harness.Repository.AddAsync(task);
        await vm.RefreshTasksAsync(task.Id);
        var steps = vm.TaskWorkspace.EditSubTasks;
        await vm.ExecuteSubTaskCommand.ExecuteAsync(steps[0]);
        Assert.NotNull(steps[0].ExecutionError);
        Assert.False(steps[0].IsCompleted);
        Assert.True(steps[1].IsLocked);
    }

    [Theory]
    [InlineData(null, TodoViewFilter.Today)]
    [InlineData(0, TodoViewFilter.Today)]
    [InlineData(2, TodoViewFilter.Future)]
    [InlineData(-1, TodoViewFilter.Overdue)]
    public async Task InboxConfirm_ShouldPreserveActiveTaskAndSupportUndo(int? offset, TodoViewFilter view)
    {
        using var harness = await TestHarness.CreateAsync();
        var vm = harness.ViewModel;
        var workspace = vm.TaskWorkspace;
        var today = DateOnly.FromDateTime(FixedUtc.UtcDateTime);
        var task = TodoItem.Create("确认测试", FixedUtc, dueDate: offset.HasValue ? today.AddDays(offset.Value) : null);
        task.Start(FixedUtc);
        await harness.Repository.AddAsync(task);
        await vm.RefreshTasksAsync(task.Id);
        var before = workspace.InboxCount;
        await vm.ConfirmInboxCommand.ExecuteAsync(workspace.SelectedTask);
        Assert.Equal(before - 1, workspace.InboxCount);
        Assert.DoesNotContain(workspace.Tasks, row => row.Id == task.Id);
        Assert.Equal(before, (await harness.Repository.GetWorkloadSummaryAsync(today)).TotalActiveCount);
        await vm.SelectViewCommand.ExecuteAsync(view);
        var confirmed = Assert.Single(workspace.Tasks, row => row.Id == task.Id);
        Assert.Equal(TodoStatus.InProgress, confirmed.Status);
        Assert.Equal(task.DueDate ?? today, confirmed.DueDate);
        await vm.UndoLatestCommand.ExecuteAsync(null);
        await vm.SelectViewCommand.ExecuteAsync(TodoViewFilter.Inbox);
        Assert.Equal(task.DueDate, Assert.Single(workspace.Tasks, row => row.Id == task.Id).DueDate);
        Assert.Equal(before, workspace.InboxCount);
    }

    [Fact]
    public async Task DirectAssistant_ShouldCreateChecklistOnFirstApplyAndOpenToday()
    {
        using var harness = await TestHarness.CreateAsync("""
            {"summary":"面试","actions":[{"type":"Create","title":"面试","notes":"线上会议\n清单：\n- [ ] 参加面试\n- [ ] 完成面试\n- [ ] 参加面试\n- [x] 投递简历"}]}
            """);
        var vm = harness.ViewModel;
        vm.IsCompact = vm.IsAgentSelected = true;
        vm.SetSearchTextWithoutAutoRefresh("unrelated");
        vm.Assistant.AgentPrompt = "面试";
        await vm.RunAgentPlanCommand.ExecuteAsync(null);
        var action = Assert.Single(vm.Assistant.ProposedActions).Action;
        Assert.Equal(new[] { "参加面试", "完成面试" }, action.SubTaskTitles);
        Assert.Equal(new DateOnly(2026, 12, 16), action.DueDate);
        Assert.DoesNotContain("[ ]", action.Notes);
        Assert.Contains("线上会议", action.Notes);
        Assert.Contains("[x] 投递简历", action.Notes);
        Assert.False(await harness.Repository.HasActiveTitleAsync("面试"));
        await vm.ApplySelectedProposalsCommand.ExecuteAsync(null);
        Assert.True(vm.TaskWorkspace.IsTodaySelected);
        Assert.True(vm.IsLibraryVisible);
        Assert.Equal("面试", vm.TaskWorkspace.SelectedTask!.Title);
        Assert.Equal(action.SubTaskTitles, vm.TaskWorkspace.EditSubTasks.Select(s => s.Title));
        await vm.UndoLatestCommand.ExecuteAsync(null);
        Assert.False(await harness.Repository.HasActiveTitleAsync("面试"));
    }

    [Fact]
    public async Task DirectAssistant_ShouldFocusNewTaskEvenWhenOtherTasksAreSelected()
    {
        using var harness = await TestHarness.CreateAsync();
        var vm = harness.ViewModel;
        vm.Assistant.AgentPrompt = "准备面试";
        await vm.RunAgentPlanCommand.ExecuteAsync(null);
        await vm.ApplySelectedProposalsCommand.ExecuteAsync(null);
        Assert.True(vm.TaskWorkspace.IsTodaySelected);
        Assert.Equal("准备面试", vm.TaskWorkspace.SelectedTask!.Title);
        Assert.NotEmpty(vm.TaskWorkspace.EditSubTasks);
        await vm.UndoLatestCommand.ExecuteAsync(null);
    }

    [Fact]
    public async Task DirectAssistant_ShouldOpenFutureThenMoveTaskToTodayOnItsDueDate()
    {
        var clock = new FixedTimeProvider(FixedUtc);
        using var harness = await TestHarness.CreateAsync(clock: clock);
        var vm = harness.ViewModel;
        vm.Assistant.AgentPrompt = "后天面试";
        await vm.RunAgentPlanCommand.ExecuteAsync(null);
        await vm.ApplySelectedProposalsCommand.ExecuteAsync(null);
        var workspace = vm.TaskWorkspace;
        Assert.True(workspace.IsFutureSelected);
        Assert.Equal("后天面试", workspace.SelectedTask!.Title);
        Assert.Equal(new DateOnly(2026, 12, 18), workspace.SelectedTask.DueDate);
        Assert.Equal(workspace.FutureCount, workspace.Tasks.Count);
        var id = workspace.SelectedTask.Id;
        clock.Now = FixedUtc.AddDays(2);
        await vm.RefreshDateAsync();
        Assert.DoesNotContain(workspace.Tasks, row => row.Id == id);
        await vm.SelectViewCommand.ExecuteAsync(TodoViewFilter.Today);
        Assert.Contains(workspace.Tasks, row => row.Id == id);
        await vm.UndoLatestCommand.ExecuteAsync(null);
    }

    [Fact]
    public async Task ExecuteSubTask_ShouldKeepResultWithItsStepAndOnlyAppendToDraftOnRequest()
    {
        using var harness = await TestHarness.CreateAsync("模拟面试自我介绍");
        var vm = harness.ViewModel;
        var workspace = vm.TaskWorkspace;
        workspace.QuickAddTitle = "面试";
        await vm.QuickAddTaskCommand.ExecuteAsync(null);
        workspace.NewSubTaskTitle = "准备自我介绍";
        await vm.AddSubTaskCommand.ExecuteAsync(null);
        var task = workspace.SelectedTask!;
        var step = Assert.Single(workspace.EditSubTasks);
        workspace.EditNotes = "未保存的草稿";
        await vm.ExecuteSubTaskCommand.ExecuteAsync(step);
        Assert.Equal("模拟面试自我介绍", step.ExecutionResult);
        Assert.False(step.IsCompleted);
        Assert.False(vm.Assistant.IsAgentRunning);
        Assert.Equal("未保存的草稿", workspace.EditNotes);
        workspace.SelectedTask = workspace.Tasks.First(row => row.Id != task.Id);
        vm.AppendExecutionCommand.Execute(step);
        Assert.DoesNotContain("模拟面试自我介绍", workspace.EditNotes);
        workspace.SelectedTask = task;
        vm.AppendExecutionCommand.Execute(Assert.Single(workspace.EditSubTasks));
        Assert.Equal("未保存的草稿\n\n准备自我介绍\n模拟面试自我介绍", workspace.EditNotes);
        Assert.Empty((await harness.Repository.GetByIdAsync(task.Id))!.Notes);
        Assert.Null(step.ExecutionResult);
    }

    [Fact]
    public async Task SmartViewsSearchAndQuickAdd_ShouldFilterAndUpdateCountsAccurately()
    {
        using var harness = await TestHarness.CreateAsync();
        var vm = harness.ViewModel;

        // Seeded data has 5 active (1 today, 2 overdue) + 1 completed.
        Assert.Equal(5, vm.TaskWorkspace.InboxCount);
        Assert.Equal(1, vm.TaskWorkspace.TodayCount);
        Assert.Equal(2, vm.TaskWorkspace.OverdueCount);
        Assert.Equal(1, vm.TaskWorkspace.CompletedCount);
        Assert.Equal(5, vm.TaskWorkspace.Tasks.Count);

        await vm.SelectViewCommand.ExecuteAsync(TodoViewFilter.Overdue);
        Assert.Equal(2, vm.TaskWorkspace.Tasks.Count);
        Assert.True(vm.TaskWorkspace.IsOverdueSelected);

        await vm.SelectViewCommand.ExecuteAsync(TodoViewFilter.Today);
        Assert.Single(vm.TaskWorkspace.Tasks);

        // Quick-add inside Today view automatically defaults dueDate = today.
        vm.TaskWorkspace.QuickAddTitle = "验证 Avalonia 快捷键体验";
        vm.TaskWorkspace.QuickAddPriorityIndex = (int)TodoPriority.High;
        await vm.QuickAddTaskCommand.ExecuteAsync(null);

        Assert.Equal(string.Empty, vm.TaskWorkspace.QuickAddTitle);
        Assert.Equal(2, vm.TaskWorkspace.TodayCount);
        Assert.Equal(6, vm.TaskWorkspace.InboxCount);

        // Search via FTS5 / short CJK fallback.
        await vm.SelectViewCommand.ExecuteAsync(TodoViewFilter.Inbox);
        vm.SetSearchTextWithoutAutoRefresh("周报");
        await vm.RefreshTasksAsync();
        Assert.Single(vm.TaskWorkspace.Tasks);
        Assert.Contains("周报", vm.TaskWorkspace.Tasks[0].Title, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TagShortcuts_ShouldUseExactTagsAndToggleOff()
    {
        using var harness = await TestHarness.CreateAsync();
        var vm = harness.ViewModel;
        Assert.Contains("work", vm.TaskWorkspace.VisibleTags);

        await vm.FilterByTagCommand.ExecuteAsync("work");
        Assert.Equal("#work", vm.TaskWorkspace.SearchText);
        Assert.Contains("work", Assert.Single(vm.TaskWorkspace.Tasks).Tags);
        Assert.DoesNotContain("release", vm.TaskWorkspace.VisibleTags);

        await vm.FilterByTagCommand.ExecuteAsync("work");
        Assert.Empty(vm.TaskWorkspace.SearchText);
        Assert.Equal(vm.TaskWorkspace.InboxCount, vm.TaskWorkspace.Tasks.Count);

        await vm.FilterByTagCommand.ExecuteAsync("wor");
        Assert.Empty(vm.TaskWorkspace.Tasks);
        Assert.False(vm.TaskWorkspace.HasVisibleTags);
    }

    [Fact]
    public async Task QuickAdd_ShouldShowNewTaskEvenFromFilteredAssistantView()
    {
        using var harness = await TestHarness.CreateAsync();
        var vm = harness.ViewModel;
        await vm.FilterByTagCommand.ExecuteAsync("release");
        vm.IsAgentSelected = true;
        vm.TaskWorkspace.QuickAddTitle = "新的记录";
        await vm.QuickAddTaskCommand.ExecuteAsync(null);

        Assert.Empty(vm.TaskWorkspace.SearchText);
        Assert.False(vm.IsAgentSelected);
        Assert.Equal("新的记录", vm.TaskWorkspace.SelectedTask?.Title);
    }

    [Fact]
    public async Task ChecklistChanges_ShouldPreserveDraftWithoutSavingIt()
    {
        using var harness = await TestHarness.CreateAsync();
        var vm = harness.ViewModel;
        await vm.SelectViewCommand.ExecuteAsync(TodoViewFilter.Today);
        var original = Assert.Single(vm.TaskWorkspace.Tasks);
        vm.TaskWorkspace.EditTitle = "待保存的标题";
        vm.TaskWorkspace.EditNotes = "第一段\n第二段";
        vm.TaskWorkspace.EditTagsText = "draft, test";
        vm.TaskWorkspace.EditDueDateText = "2026-12-18";
        vm.TaskWorkspace.EditPriorityIndex = (int)TodoPriority.Low;
        vm.TaskWorkspace.EditStatusIndex = (int)TodoStatus.InProgress;

        vm.TaskWorkspace.NewSubTaskTitle = "新增步骤";
        await vm.AddSubTaskCommand.ExecuteAsync(null);
        Assert.Empty(vm.TaskWorkspace.NewSubTaskTitle);
        vm.TaskWorkspace.NewSubTaskTitle = "尚未添加";
        await vm.ToggleSubTaskCommand.ExecuteAsync(vm.TaskWorkspace.EditSubTasks.Last());
        Assert.True(vm.TaskWorkspace.EditSubTasks.Last().IsCompleted);
        await vm.RemoveSubTaskCommand.ExecuteAsync(vm.TaskWorkspace.EditSubTasks.Last());

        Assert.Equal(original.SubTaskTotal, vm.TaskWorkspace.EditSubTasks.Count);
        Assert.Equal("尚未添加", vm.TaskWorkspace.NewSubTaskTitle);
        Assert.Equal("待保存的标题", vm.TaskWorkspace.EditTitle);
        Assert.Equal("第一段\n第二段", vm.TaskWorkspace.EditNotes);
        Assert.Equal("draft, test", vm.TaskWorkspace.EditTagsText);
        Assert.Equal("2026-12-18", vm.TaskWorkspace.EditDueDateText);
        Assert.Equal((int)TodoPriority.Low, vm.TaskWorkspace.EditPriorityIndex);
        Assert.Equal((int)TodoStatus.InProgress, vm.TaskWorkspace.EditStatusIndex);
        var persisted = await harness.Repository.GetByIdAsync(original.Id);
        Assert.Equal(original.Notes, persisted?.Notes);
        Assert.Equal(original.Title, persisted?.Title);
    }

    [Fact]
    public async Task NoteText_ShouldSurviveSwitchUntilExplicitSave()
    {
        using var harness = await TestHarness.CreateAsync();
        var vm = harness.ViewModel;
        var original = vm.TaskWorkspace.Tasks[0];
        vm.TaskWorkspace.EditNotes = "未保存的正文";
        vm.TaskWorkspace.EditTitle = "草稿标题";
        vm.TaskWorkspace.SelectedTask = vm.TaskWorkspace.Tasks[1];
        Assert.False(vm.TaskWorkspace.HasUnsavedText);
        vm.TaskWorkspace.SelectedTask = original;
        Assert.True(vm.TaskWorkspace.HasUnsavedText);
        Assert.Equal("未保存的正文", vm.TaskWorkspace.EditNotes);
        Assert.Equal(original.Notes, (await harness.Repository.GetByIdAsync(original.Id))!.Notes);
        await vm.SaveSelectedTaskCommand.ExecuteAsync(null);
        Assert.False(vm.TaskWorkspace.HasUnsavedText);
        Assert.Equal("未保存的正文", (await harness.Repository.GetByIdAsync(original.Id))!.Notes);
    }

    [Fact]
    public async Task NoteEditor_ShouldSaveOnlyOnRequestAndDeriveOptionalTitle()
    {
        using var harness = await TestHarness.CreateAsync();
        var vm = harness.ViewModel;
        var before = vm.TaskWorkspace.InboxCount;
        vm.TaskWorkspace.IsWritingNote = true;
        await vm.SaveNewNoteCommand.ExecuteAsync(null);
        Assert.NotNull(vm.TaskWorkspace.NewNoteError);
        Assert.Equal(before, vm.TaskWorkspace.InboxCount);

        await vm.SelectViewCommand.ExecuteAsync(TodoViewFilter.Today);
        vm.TaskWorkspace.NewNoteBody = "  会议纪要\n\n核对排期\n通知同事";
        await vm.SaveNewNoteCommand.ExecuteAsync(null);
        Assert.False(vm.TaskWorkspace.IsWritingNote);
        Assert.Equal("会议纪要", vm.TaskWorkspace.EditTitle);
        Assert.Contains("通知同事", vm.TaskWorkspace.EditNotes, StringComparison.Ordinal);
        Assert.True(vm.TaskWorkspace.SelectedTask?.IsDueToday);
        Assert.Equal(before + 1, vm.TaskWorkspace.InboxCount);
        Assert.Empty(vm.TaskWorkspace.NewNoteBody);
    }

    [Fact]
    public async Task ExtractChecklist_ShouldDeduplicateReviewApplyAndUndoWithoutChangingNotes()
    {
        using var harness = await TestHarness.CreateAsync();
        var vm = harness.ViewModel;
        vm.TaskWorkspace.NewNoteTitle = "周会";
        vm.TaskWorkspace.NewNoteBody = "本周安排：\n- [x] 预订会议室\n- [ ] 确认时间\n1. 准备材料\n确认时间\n✓ 记录结论";
        await vm.SaveNewNoteCommand.ExecuteAsync(null);
        var note = Assert.Single(vm.TaskWorkspace.Tasks, task => task.Title == "周会");
        await vm.ExtractChecklistCommand.ExecuteAsync(null);
        Assert.True(vm.IsAgentSelected);
        Assert.True(vm.Assistant.HasPendingPlan);
        Assert.Equal(new[] { "确认时间", "准备材料" }, vm.Assistant.ProposedActions.Select(a => a.HeaderTitle));
        Assert.Empty((await harness.Repository.GetByIdAsync(note.Id))!.SubTasks);

        vm.Assistant.ProposedActions[1].IsSelected = false;
        await vm.ApplySelectedProposalsCommand.ExecuteAsync(null);
        var saved = await harness.Repository.GetByIdAsync(note.Id);
        Assert.Equal(note.Notes, saved!.Notes);
        Assert.Equal("确认时间", Assert.Single(saved.SubTasks).Title);
        await vm.ExtractChecklistCommand.ExecuteAsync(null);
        Assert.Equal("准备材料", Assert.Single(vm.Assistant.ProposedActions).HeaderTitle);
        vm.DismissProposalCommand.Execute(null);
        vm.TaskWorkspace.EditNotes += "\n未保存的补充";
        await vm.UndoLatestCommand.ExecuteAsync(null);
        Assert.Empty(vm.TaskWorkspace.EditSubTasks);
        Assert.EndsWith("未保存的补充", vm.TaskWorkspace.EditNotes, StringComparison.Ordinal);
        Assert.Equal(note.Notes, (await harness.Repository.GetByIdAsync(note.Id))!.Notes);
    }

    [Fact]
    public async Task ExtractChecklist_ShouldRejectChangedSelectionAndChangedSource()
    {
        using var harness = await TestHarness.CreateAsync();
        var vm = harness.ViewModel;
        var original = vm.TaskWorkspace.Tasks[0];
        vm.TaskWorkspace.EditNotes = "原文\n只提取这一行";
        await vm.ExtractChecklistCommand.ExecuteAsync("只提取这一行");
        Assert.Equal("只提取这一行", Assert.Single(vm.Assistant.ProposedActions).HeaderTitle);
        vm.TaskWorkspace.EditNotes = "修改后的便签";
        await vm.ApplySelectedProposalsCommand.ExecuteAsync(null);
        Assert.NotNull(vm.Assistant.AgentErrorMessage);
        Assert.True(vm.Assistant.HasPendingPlan);
        vm.TaskWorkspace.SelectedTask = vm.TaskWorkspace.Tasks[1];
        await vm.ApplySelectedProposalsCommand.ExecuteAsync(null);
        Assert.True(vm.Assistant.HasPendingPlan);
        Assert.Equal(original.SubTaskTotal, (await harness.Repository.GetByIdAsync(original.Id))!.SubTasks.Count);
    }

    [Fact]
    public async Task CompactLayout_ShouldKeepEditorVisibleAndRestorePreviousLibraryState()
    {
        using var harness = await TestHarness.CreateAsync();
        var vm = harness.ViewModel;
        vm.IsCompact = true;
        vm.ToggleAgentCommand.Execute(null);
        Assert.False(vm.IsLibraryVisible);
        vm.IsCompact = false;
        Assert.True(vm.IsLibraryVisible);
        vm.IsCompact = true;
        vm.ToggleAgentCommand.Execute(null);
        Assert.True(vm.IsLibraryVisible);
        vm.ToggleLibraryCommand.Execute(null);
        vm.ToggleAgentCommand.Execute(null);
        vm.ToggleAgentCommand.Execute(null);
        Assert.False(vm.IsLibraryVisible);
    }

    [Fact]
    public async Task DeleteAndUndo_ShouldShowToastAndRestoreDeletedTask()
    {
        using var harness = await TestHarness.CreateAsync();
        var vm = harness.ViewModel;

        var target = vm.TaskWorkspace.Tasks[0];
        var initialCount = vm.TaskWorkspace.InboxCount;

        await vm.DeleteTaskCommand.ExecuteAsync(target);

        Assert.Equal(initialCount - 1, vm.TaskWorkspace.InboxCount);
        Assert.True(vm.IsUndoToastVisible);
        Assert.True(vm.CanUndo);
        Assert.DoesNotContain(vm.TaskWorkspace.Tasks, t => t.Id == target.Id);

        await vm.UndoLatestCommand.ExecuteAsync(null);

        Assert.Equal(initialCount, vm.TaskWorkspace.InboxCount);
        Assert.False(vm.IsUndoToastVisible);
        Assert.Contains(vm.TaskWorkspace.Tasks, t => t.Id == target.Id);
    }

    [Fact]
    public async Task AgentProposalWorkflow_PartialApplyAndBatchUndo_ShouldWorkEndToEnd()
    {
        using var harness = await TestHarness.CreateAsync();
        var vm = harness.ViewModel;

        Assert.Equal(2, vm.TaskWorkspace.OverdueCount);

        // Run one-click Demo overdue triage sample.
        await vm.RunSampleOverdueTriageCommand.ExecuteAsync(null);

        Assert.True(vm.Assistant.HasPendingPlan);
        Assert.True(vm.Assistant.HasTrace);
        Assert.NotEmpty(vm.Assistant.TraceSteps);
        Assert.True(vm.Assistant.ProposedActions.Count >= 2);
        Assert.Equal(vm.Assistant.ProposedActions.Count, vm.Assistant.SelectedProposalCount);

        // Uncheck the last proposal item to test selective approval.
        vm.Assistant.ProposedActions[^1].IsSelected = false;
        Assert.Equal(vm.Assistant.ProposedActions.Count - 1, vm.Assistant.SelectedProposalCount);

        await vm.ApplySelectedProposalsCommand.ExecuteAsync(null);

        Assert.False(vm.Assistant.HasPendingPlan);
        Assert.True(vm.IsUndoToastVisible);
        Assert.True(vm.CanUndo);
        Assert.True(vm.TaskWorkspace.OverdueCount < 2);

        // Undo the entire Agent batch and confirm overdue count returns to 2.
        await vm.UndoLatestCommand.ExecuteAsync(null);
        Assert.Equal(2, vm.TaskWorkspace.OverdueCount);
    }

    [Fact]
    public async Task DismissProposal_ShouldLeaveDatabaseUntouched()
    {
        using var harness = await TestHarness.CreateAsync();
        var vm = harness.ViewModel;

        await vm.RunSampleSplitComplexTaskCommand.ExecuteAsync(null);
        Assert.True(vm.Assistant.HasPendingPlan);

        var splitTargetId = vm.Assistant.ProposedActions[0].Action.TargetTaskId;
        Assert.NotNull(splitTargetId);

        vm.DismissProposalCommand.Execute(null);
        Assert.False(vm.Assistant.HasPendingPlan);
        Assert.Empty(vm.Assistant.ProposedActions);

        var dbItem = await harness.Repository.GetByIdAsync(splitTargetId.Value);
        Assert.NotNull(dbItem);
        Assert.Empty(dbItem.SubTasks);
    }

    [Fact]
    public async Task ThemeToggle_ShouldPersistAndRaiseThemeChanged()
    {
        using var harness = await TestHarness.CreateAsync();
        var vm = harness.ViewModel;

        AppThemePreference? observedTheme = null;
        vm.ThemeChanged += (_, theme) => observedTheme = theme;

        await vm.ToggleThemeCommand.ExecuteAsync(null);

        Assert.True(vm.IsDarkTheme);
        Assert.Equal(AppThemePreference.Dark, observedTheme);

        var reloaded = await harness.SettingsStore.LoadAsync();
        Assert.Equal(AppThemePreference.Dark, reloaded.Theme);
    }

    private sealed class TestHarness : IDisposable
    {
        private readonly string _tempDir;
        private readonly UndoService _undoService;
        private readonly AgentRunnerFactory _agentFactory;

        private TestHarness(
            string tempDir,
            SqliteTodoRepository repository,
            UndoService undoService,
            AppSettingsStore settingsStore,
            AgentRunnerFactory agentFactory,
            MainWindowViewModel viewModel)
        {
            _tempDir = tempDir;
            Repository = repository;
            _undoService = undoService;
            SettingsStore = settingsStore;
            _agentFactory = agentFactory;
            ViewModel = viewModel;
        }

        public SqliteTodoRepository Repository { get; }

        public AppSettingsStore SettingsStore { get; }

        public MainWindowViewModel ViewModel { get; }

        public static async Task<TestHarness> CreateAsync(string? modelResponse = null, FixedTimeProvider? clock = null)
        {
            var tempDir = Path.Combine(Path.GetTempPath(), $"todoagent-vm-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);

            var timeProvider = clock ?? new FixedTimeProvider(FixedUtc);
            var repo = new SqliteTodoRepository("Data Source=:memory:");
            var undo = new UndoService(repo);
            var settingsStore = new AppSettingsStore(Path.Combine(tempDir, "settings.json"));
            var agentFactory = new AgentRunnerFactory(repo, settingsStore, timeProvider);
            var vm = new MainWindowViewModel(
                repo,
                undo,
                settingsStore,
                modelResponse is null ? agentFactory : new TestRunner(repo, timeProvider, modelResponse),
                timeProvider,
                logger: null,
                undoToastDuration: TimeSpan.FromSeconds(30));

            await vm.InitializeAsync(seedIfEmpty: true);
            return new TestHarness(tempDir, repo, undo, settingsStore, agentFactory, vm);
        }

        public void Dispose()
        {
            ViewModel.Dispose();
            _agentFactory.Dispose();
            _undoService.Dispose();
            Repository.Dispose();
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
    }

    private sealed class TestRunner(SqliteTodoRepository repo, TimeProvider time, string response)
        : IAgentRunnerFactory, ILlmClient
    {
        public string ModeName => "Test";
        public string ModelName => "Replay";
        public string FormatModeBadge(AppSettings settings) => ModeName;
        public TaskPlanningAgent Create(AppSettings settings) =>
            new(this, new TodoReadTools(repo, time), new ActionPlanValidator(repo, timeProvider: time), time);
        public Task<LlmCompletionResponse> CompleteAsync(LlmCompletionRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new LlmCompletionResponse(response, [], ModelName));
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = utcNow;

        public override DateTimeOffset GetUtcNow() => Now;

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }
}
