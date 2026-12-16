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
