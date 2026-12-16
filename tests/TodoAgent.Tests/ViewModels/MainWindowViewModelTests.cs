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
    public async Task SmartViewsSearchAndQuickAdd_ShouldFilterAndUpdateCountsAccurately()
    {
        using var harness = await TestHarness.CreateAsync();
        var vm = harness.ViewModel;

        // Seeded data has 5 active (1 today, 2 overdue) + 1 completed.
        Assert.Equal(5, vm.InboxCount);
        Assert.Equal(1, vm.TodayCount);
        Assert.Equal(2, vm.OverdueCount);
        Assert.Equal(1, vm.CompletedCount);
        Assert.Equal(5, vm.Tasks.Count);

        await vm.SelectViewCommand.ExecuteAsync(TodoViewFilter.Overdue);
        Assert.Equal(2, vm.Tasks.Count);
        Assert.True(vm.IsOverdueSelected);

        await vm.SelectViewCommand.ExecuteAsync(TodoViewFilter.Today);
        Assert.Single(vm.Tasks);

        // Quick-add inside Today view automatically defaults dueDate = today.
        vm.QuickAddTitle = "验证 Avalonia 快捷键体验";
        vm.QuickAddPriorityIndex = (int)TodoPriority.High;
        await vm.QuickAddTaskCommand.ExecuteAsync(null);

        Assert.Equal(string.Empty, vm.QuickAddTitle);
        Assert.Equal(2, vm.TodayCount);
        Assert.Equal(6, vm.InboxCount);

        // Search via FTS5 / short CJK fallback.
        await vm.SelectViewCommand.ExecuteAsync(TodoViewFilter.Inbox);
        vm.SetSearchTextWithoutAutoRefresh("周报");
        await vm.RefreshTasksAsync();
        Assert.Single(vm.Tasks);
        Assert.Contains("周报", vm.Tasks[0].Title, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TagShortcuts_ShouldUseExactTagsAndToggleOff()
    {
        using var harness = await TestHarness.CreateAsync();
        var vm = harness.ViewModel;
        Assert.Contains("work", vm.VisibleTags);

        await vm.FilterByTagCommand.ExecuteAsync("work");
        Assert.Equal("#work", vm.SearchText);
        Assert.Contains("work", Assert.Single(vm.Tasks).Tags);
        Assert.DoesNotContain("release", vm.VisibleTags);

        await vm.FilterByTagCommand.ExecuteAsync("work");
        Assert.Empty(vm.SearchText);
        Assert.Equal(vm.InboxCount, vm.Tasks.Count);

        await vm.FilterByTagCommand.ExecuteAsync("wor");
        Assert.Empty(vm.Tasks);
        Assert.False(vm.HasVisibleTags);
    }

    [Fact]
    public async Task QuickAdd_ShouldShowNewTaskEvenFromFilteredAssistantView()
    {
        using var harness = await TestHarness.CreateAsync();
        var vm = harness.ViewModel;
        await vm.FilterByTagCommand.ExecuteAsync("release");
        vm.IsAgentSelected = true;
        vm.QuickAddTitle = "新的记录";
        await vm.QuickAddTaskCommand.ExecuteAsync(null);

        Assert.Empty(vm.SearchText);
        Assert.False(vm.IsAgentSelected);
        Assert.Equal("新的记录", vm.SelectedTask?.Title);
    }

    [Fact]
    public async Task ChecklistChanges_ShouldPreserveDraftWithoutSavingIt()
    {
        using var harness = await TestHarness.CreateAsync();
        var vm = harness.ViewModel;
        await vm.SelectViewCommand.ExecuteAsync(TodoViewFilter.Today);
        var original = Assert.Single(vm.Tasks);
        vm.EditTitle = "待保存的标题";
        vm.EditNotes = "第一段\n第二段";
        vm.EditTagsText = "draft, test";
        vm.EditDueDateText = "2026-12-18";
        vm.EditPriorityIndex = (int)TodoPriority.Low;
        vm.EditStatusIndex = (int)TodoStatus.InProgress;

        vm.NewSubTaskTitle = "新增步骤";
        await vm.AddSubTaskCommand.ExecuteAsync(null);
        Assert.Empty(vm.NewSubTaskTitle);
        vm.NewSubTaskTitle = "尚未添加";
        await vm.ToggleSubTaskCommand.ExecuteAsync(vm.EditSubTasks.Last());
        Assert.True(vm.EditSubTasks.Last().IsCompleted);
        await vm.RemoveSubTaskCommand.ExecuteAsync(vm.EditSubTasks.Last());

        Assert.Equal(original.SubTaskTotal, vm.EditSubTasks.Count);
        Assert.Equal("尚未添加", vm.NewSubTaskTitle);
        Assert.Equal("待保存的标题", vm.EditTitle);
        Assert.Equal("第一段\n第二段", vm.EditNotes);
        Assert.Equal("draft, test", vm.EditTagsText);
        Assert.Equal("2026-12-18", vm.EditDueDateText);
        Assert.Equal((int)TodoPriority.Low, vm.EditPriorityIndex);
        Assert.Equal((int)TodoStatus.InProgress, vm.EditStatusIndex);
        var persisted = await harness.Repository.GetByIdAsync(original.Id);
        Assert.Equal(original.Notes, persisted?.Notes);
        Assert.Equal(original.Title, persisted?.Title);
    }

    [Fact]
    public async Task NoteText_ShouldSurviveSwitchUntilExplicitSave()
    {
        using var harness = await TestHarness.CreateAsync();
        var vm = harness.ViewModel;
        var original = vm.Tasks[0];
        vm.EditNotes = "未保存的正文";
        vm.EditTitle = "草稿标题";
        vm.SelectedTask = vm.Tasks[1];
        Assert.False(vm.HasUnsavedText);
        vm.SelectedTask = original;
        Assert.True(vm.HasUnsavedText);
        Assert.Equal("未保存的正文", vm.EditNotes);
        Assert.Equal(original.Notes, (await harness.Repository.GetByIdAsync(original.Id))!.Notes);
        await vm.SaveSelectedTaskCommand.ExecuteAsync(null);
        Assert.False(vm.HasUnsavedText);
        Assert.Equal("未保存的正文", (await harness.Repository.GetByIdAsync(original.Id))!.Notes);
    }

    [Fact]
    public async Task NoteEditor_ShouldSaveOnlyOnRequestAndDeriveOptionalTitle()
    {
        using var harness = await TestHarness.CreateAsync();
        var vm = harness.ViewModel;
        var before = vm.InboxCount;
        vm.IsWritingNote = true;
        await vm.SaveNewNoteCommand.ExecuteAsync(null);
        Assert.NotNull(vm.NewNoteError);
        Assert.Equal(before, vm.InboxCount);

        await vm.SelectViewCommand.ExecuteAsync(TodoViewFilter.Today);
        vm.NewNoteBody = "  会议纪要\n\n核对排期\n通知同事";
        await vm.SaveNewNoteCommand.ExecuteAsync(null);
        Assert.False(vm.IsWritingNote);
        Assert.Equal("会议纪要", vm.EditTitle);
        Assert.Contains("通知同事", vm.EditNotes, StringComparison.Ordinal);
        Assert.True(vm.SelectedTask?.IsDueToday);
        Assert.Equal(before + 1, vm.InboxCount);
        Assert.Empty(vm.NewNoteBody);
    }

    [Fact]
    public async Task ExtractChecklist_ShouldDeduplicateReviewApplyAndUndoWithoutChangingNotes()
    {
        using var harness = await TestHarness.CreateAsync();
        var vm = harness.ViewModel;
        vm.NewNoteTitle = "周会";
        vm.NewNoteBody = "本周安排：\n- [x] 预订会议室\n- [ ] 确认时间\n1. 准备材料\n确认时间\n✓ 记录结论";
        await vm.SaveNewNoteCommand.ExecuteAsync(null);
        var note = Assert.Single(vm.Tasks, task => task.Title == "周会");
        await vm.ExtractChecklistCommand.ExecuteAsync(null);
        Assert.True(vm.IsAgentSelected);
        Assert.True(vm.HasPendingPlan);
        Assert.Equal(new[] { "确认时间", "准备材料" }, vm.ProposedActions.Select(a => a.HeaderTitle));
        Assert.Empty((await harness.Repository.GetByIdAsync(note.Id))!.SubTasks);

        vm.ProposedActions[1].IsSelected = false;
        await vm.ApplySelectedProposalsCommand.ExecuteAsync(null);
        var saved = await harness.Repository.GetByIdAsync(note.Id);
        Assert.Equal(note.Notes, saved!.Notes);
        Assert.Equal("确认时间", Assert.Single(saved.SubTasks).Title);
        await vm.ExtractChecklistCommand.ExecuteAsync(null);
        Assert.Equal("准备材料", Assert.Single(vm.ProposedActions).HeaderTitle);
        vm.DismissProposalCommand.Execute(null);
        vm.EditNotes += "\n未保存的补充";
        await vm.UndoLatestCommand.ExecuteAsync(null);
        Assert.Empty(vm.EditSubTasks);
        Assert.EndsWith("未保存的补充", vm.EditNotes, StringComparison.Ordinal);
        Assert.Equal(note.Notes, (await harness.Repository.GetByIdAsync(note.Id))!.Notes);
    }

    [Fact]
    public async Task ExtractChecklist_ShouldRejectChangedSelectionAndChangedSource()
    {
        using var harness = await TestHarness.CreateAsync();
        var vm = harness.ViewModel;
        var original = vm.Tasks[0];
        vm.EditNotes = "原文\n只提取这一行";
        await vm.ExtractChecklistCommand.ExecuteAsync("只提取这一行");
        Assert.Equal("只提取这一行", Assert.Single(vm.ProposedActions).HeaderTitle);
        vm.EditNotes = "修改后的便签";
        await vm.ApplySelectedProposalsCommand.ExecuteAsync(null);
        Assert.NotNull(vm.AgentErrorMessage);
        Assert.True(vm.HasPendingPlan);
        vm.SelectedTask = vm.Tasks[1];
        await vm.ApplySelectedProposalsCommand.ExecuteAsync(null);
        Assert.True(vm.HasPendingPlan);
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

        var target = vm.Tasks[0];
        var initialCount = vm.InboxCount;

        await vm.DeleteTaskCommand.ExecuteAsync(target);

        Assert.Equal(initialCount - 1, vm.InboxCount);
        Assert.True(vm.IsUndoToastVisible);
        Assert.True(vm.CanUndo);
        Assert.DoesNotContain(vm.Tasks, t => t.Id == target.Id);

        await vm.UndoLatestCommand.ExecuteAsync(null);

        Assert.Equal(initialCount, vm.InboxCount);
        Assert.False(vm.IsUndoToastVisible);
        Assert.Contains(vm.Tasks, t => t.Id == target.Id);
    }

    [Fact]
    public async Task AgentProposalWorkflow_PartialApplyAndBatchUndo_ShouldWorkEndToEnd()
    {
        using var harness = await TestHarness.CreateAsync();
        var vm = harness.ViewModel;

        Assert.Equal(2, vm.OverdueCount);

        // Run one-click Demo overdue triage sample.
        await vm.RunSampleOverdueTriageCommand.ExecuteAsync(null);

        Assert.True(vm.HasPendingPlan);
        Assert.True(vm.HasTrace);
        Assert.NotEmpty(vm.TraceSteps);
        Assert.True(vm.ProposedActions.Count >= 2);
        Assert.Equal(vm.ProposedActions.Count, vm.SelectedProposalCount);

        // Uncheck the last proposal item to test selective approval.
        vm.ProposedActions[^1].IsSelected = false;
        Assert.Equal(vm.ProposedActions.Count - 1, vm.SelectedProposalCount);

        await vm.ApplySelectedProposalsCommand.ExecuteAsync(null);

        Assert.False(vm.HasPendingPlan);
        Assert.True(vm.IsUndoToastVisible);
        Assert.True(vm.CanUndo);
        Assert.True(vm.OverdueCount < 2);

        // Undo the entire Agent batch and confirm overdue count returns to 2.
        await vm.UndoLatestCommand.ExecuteAsync(null);
        Assert.Equal(2, vm.OverdueCount);
    }

    [Fact]
    public async Task DismissProposal_ShouldLeaveDatabaseUntouched()
    {
        using var harness = await TestHarness.CreateAsync();
        var vm = harness.ViewModel;

        await vm.RunSampleSplitComplexTaskCommand.ExecuteAsync(null);
        Assert.True(vm.HasPendingPlan);

        var splitTargetId = vm.ProposedActions[0].Action.TargetTaskId;
        Assert.NotNull(splitTargetId);

        vm.DismissProposalCommand.Execute(null);
        Assert.False(vm.HasPendingPlan);
        Assert.Empty(vm.ProposedActions);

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

        public static async Task<TestHarness> CreateAsync()
        {
            var tempDir = Path.Combine(Path.GetTempPath(), $"todoagent-vm-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);

            var timeProvider = new FixedTimeProvider(FixedUtc);
            var repo = new SqliteTodoRepository("Data Source=:memory:");
            var undo = new UndoService(repo);
            var settingsStore = new AppSettingsStore(Path.Combine(tempDir, "settings.json"));
            var agentFactory = new AgentRunnerFactory(repo, settingsStore, timeProvider);
            var vm = new MainWindowViewModel(
                repo,
                undo,
                settingsStore,
                agentFactory,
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

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }
}
