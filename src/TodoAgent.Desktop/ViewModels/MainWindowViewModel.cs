using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Serilog;
using TodoAgent.Agent.Orchestration;
using TodoAgent.Desktop.Services;
using TodoAgent.Domain.Abstractions;
using TodoAgent.Domain.Agent;
using TodoAgent.Domain.Models;
using TodoAgent.Domain.Undo;
using TodoAgent.Domain.Validation;
using TodoAgent.Infrastructure.Persistence;
using TodoAgent.Infrastructure.Settings;

namespace TodoAgent.Desktop.ViewModels;

public sealed partial class MainWindowViewModel : ObservableObject, IDisposable
{
    public const string SamplePromptOverdueTriage = "整理逾期任务并重排今日优先级";
    public const string SamplePromptSplitComplex = "帮我把最复杂的任务拆解为可执行子任务";

    private readonly ITodoRepository _repository;
    private readonly IUndoService _undoService;
    private readonly AppSettingsStore _settingsStore;
    private readonly IAgentRunnerFactory _agentRunnerFactory;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger? _logger;
    private readonly TimeSpan _undoToastDuration;

    private AppSettings _currentSettings = new();
    private AgentActionPlan? _pendingPlan;
    private CancellationTokenSource? _agentCts;
    private CancellationTokenSource? _toastCts;
    private bool _suppressSearchReload;

    [ObservableProperty]
    private string _title = "TodoAgent";

    [ObservableProperty]
    private string _statusMessage = "就绪";

    [ObservableProperty]
    private TodoViewFilter _selectedView = TodoViewFilter.Inbox;

    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    private string _quickAddTitle = string.Empty;

    [ObservableProperty]
    private int _quickAddPriorityIndex = (int)TodoPriority.Medium;

    [ObservableProperty]
    private TodoItemRowViewModel? _selectedTask;

    [ObservableProperty]
    private int _selectedRightTabIndex;

    // Smart view badge counts
    [ObservableProperty]
    private int _inboxCount;

    [ObservableProperty]
    private int _todayCount;

    [ObservableProperty]
    private int _overdueCount;

    [ObservableProperty]
    private int _completedCount;

    [ObservableProperty]
    private int _archivedCount;

    // Task detail editor fields
    [ObservableProperty]
    private string _editTitle = string.Empty;

    [ObservableProperty]
    private string _editNotes = string.Empty;

    [ObservableProperty]
    private int _editStatusIndex;

    [ObservableProperty]
    private int _editPriorityIndex = (int)TodoPriority.Medium;

    [ObservableProperty]
    private string _editDueDateText = string.Empty;

    [ObservableProperty]
    private string _editTagsText = string.Empty;

    [ObservableProperty]
    private string _newSubTaskTitle = string.Empty;

    [ObservableProperty]
    private string? _detailErrorMessage;

    // Undo Toast
    [ObservableProperty]
    private bool _isUndoToastVisible;

    [ObservableProperty]
    private string _undoToastMessage = string.Empty;

    [ObservableProperty]
    private bool _canUndo;

    // Theme & mode badge
    [ObservableProperty]
    private string _modeBadgeText = "Demo 本地引擎";

    [ObservableProperty]
    private bool _isDarkTheme;

    // AI Agent panel
    [ObservableProperty]
    private string _agentPrompt = string.Empty;

    [ObservableProperty]
    private bool _isAgentRunning;

    [ObservableProperty]
    private string? _agentErrorMessage;

    [ObservableProperty]
    private string _currentPlanSummary = string.Empty;

    [ObservableProperty]
    private bool _hasPendingPlan;

    [ObservableProperty]
    private int _selectedProposalCount;

    [ObservableProperty]
    private bool _hasTrace;

    [ObservableProperty]
    private string _traceSummaryLine = string.Empty;

    public MainWindowViewModel(
        ITodoRepository repository,
        IUndoService undoService,
        AppSettingsStore settingsStore,
        IAgentRunnerFactory agentRunnerFactory,
        TimeProvider? timeProvider = null,
        ILogger? logger = null,
        TimeSpan? undoToastDuration = null)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(undoService);
        ArgumentNullException.ThrowIfNull(settingsStore);
        ArgumentNullException.ThrowIfNull(agentRunnerFactory);

        _repository = repository;
        _undoService = undoService;
        _settingsStore = settingsStore;
        _agentRunnerFactory = agentRunnerFactory;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger;
        _undoToastDuration = undoToastDuration ?? TimeSpan.FromSeconds(5);

        _undoService.StateChanged += OnUndoStateChanged;
        CanUndo = _undoService.CanUndo;
    }

    public event EventHandler<AppThemePreference>? ThemeChanged;

    public ObservableCollection<TodoItemRowViewModel> Tasks { get; } = [];

    public ObservableCollection<SubTaskItemViewModel> EditSubTasks { get; } = [];

    public ObservableCollection<ProposedActionItemViewModel> ProposedActions { get; } = [];

    public ObservableCollection<TraceStepViewModel> TraceSteps { get; } = [];

    public AppSettings CurrentSettings => _currentSettings;

    public bool HasSelectedTask => SelectedTask is not null;

    public bool IsTaskListEmpty => Tasks.Count == 0;

    public bool CanApplyProposal => HasPendingPlan && SelectedProposalCount > 0 && !IsAgentRunning;

    public bool IsInboxSelected => SelectedView == TodoViewFilter.Inbox;

    public bool IsTodaySelected => SelectedView == TodoViewFilter.Today;

    public bool IsOverdueSelected => SelectedView == TodoViewFilter.Overdue;

    public bool IsCompletedSelected => SelectedView == TodoViewFilter.Completed;

    public bool IsArchivedSelected => SelectedView == TodoViewFilter.Archived;

    public string CurrentViewTitle => SelectedView switch
    {
        TodoViewFilter.Inbox => "收件箱",
        TodoViewFilter.Today => "今日待办",
        TodoViewFilter.Overdue => "已逾期",
        TodoViewFilter.Completed => "已完成",
        TodoViewFilter.Archived => "已归档",
        _ => "全部任务",
    };

    public string ApplyProposalButtonText => $"确认应用所选变更 ({SelectedProposalCount})";

    public string ThemeToggleLabel => IsDarkTheme ? "☀ 浅色主题" : "🌙 深色主题";

    public async Task InitializeAsync(bool seedIfEmpty = true, CancellationToken cancellationToken = default)
    {
        _currentSettings = await _settingsStore.LoadAsync(cancellationToken).ConfigureAwait(true);
        SyncSettingsToUi(_currentSettings);

        await _repository.InitializeAsync(cancellationToken).ConfigureAwait(true);
        if (seedIfEmpty)
        {
            var today = DomainRules.GetLocalToday(_timeProvider);
            var seeded = await SampleDataSeeder
                .SeedIfEmptyAsync(_repository, today, _timeProvider.GetUtcNow(), cancellationToken)
                .ConfigureAwait(true);
            if (seeded)
            {
                StatusMessage = "已加载首次启动演示任务，可直接在右侧体验 AI 规划助手";
            }
        }

        await RefreshTasksAsync(preserveSelectionId: null, cancellationToken).ConfigureAwait(true);
    }

    public async Task RefreshTasksAsync(Guid? preserveSelectionId = null, CancellationToken cancellationToken = default)
    {
        var today = DomainRules.GetLocalToday(_timeProvider);
        var query = new TodoQuery(
            view: SelectedView,
            searchText: string.IsNullOrWhiteSpace(SearchText) ? null : SearchText);

        var items = await _repository.QueryAsync(query, today, cancellationToken).ConfigureAwait(true);
        var summary = await _repository.GetWorkloadSummaryAsync(today, cancellationToken).ConfigureAwait(true);

        InboxCount = summary.TotalActiveCount;
        TodayCount = summary.DueTodayCount;
        OverdueCount = summary.OverdueCount;
        CompletedCount = summary.CompletedCount;
        ArchivedCount = summary.ArchivedCount;

        var targetSelectId = preserveSelectionId ?? SelectedTask?.Id;

        Tasks.Clear();
        foreach (var item in items)
        {
            Tasks.Add(new TodoItemRowViewModel(item, today));
        }

        OnPropertyChanged(nameof(IsTaskListEmpty));

        if (targetSelectId is { } id)
        {
            SelectedTask = Tasks.FirstOrDefault(t => t.Id == id) ?? Tasks.FirstOrDefault();
        }
        else
        {
            SelectedTask = Tasks.FirstOrDefault();
        }
    }

    [RelayCommand]
    private Task SelectViewAsync(TodoViewFilter view)
    {
        SelectedView = view;
        return RefreshTasksAsync();
    }

    [RelayCommand]
    private void ClearSearch()
    {
        SearchText = string.Empty;
    }

    [RelayCommand]
    private async Task QuickAddTaskAsync()
    {
        if (string.IsNullOrWhiteSpace(QuickAddTitle))
        {
            return;
        }

        try
        {
            var today = DomainRules.GetLocalToday(_timeProvider);
            var priority = Enum.IsDefined(typeof(TodoPriority), QuickAddPriorityIndex)
                ? (TodoPriority)QuickAddPriorityIndex
                : TodoPriority.Medium;

            DateOnly? defaultDueDate = SelectedView == TodoViewFilter.Today ? today : null;
            var item = TodoItem.Create(
                title: QuickAddTitle,
                now: _timeProvider.GetUtcNow(),
                priority: priority,
                dueDate: defaultDueDate);

            await _repository.AddAsync(item).ConfigureAwait(true);
            QuickAddTitle = string.Empty;

            if (SelectedView is TodoViewFilter.Completed or TodoViewFilter.Archived or TodoViewFilter.Overdue)
            {
                SelectedView = TodoViewFilter.Inbox;
            }

            await RefreshTasksAsync(preserveSelectionId: item.Id).ConfigureAwait(true);
            StatusMessage = $"已创建任务「{item.Title}」";
        }
        catch (DomainException ex)
        {
            StatusMessage = ex.Message;
        }
    }

    [RelayCommand]
    private async Task ToggleTaskCompletionAsync(TodoItemRowViewModel? row)
    {
        if (row is null)
        {
            return;
        }

        var item = row.Model.Clone();
        var now = _timeProvider.GetUtcNow();
        if (item.Status == TodoStatus.Completed)
        {
            item.Reopen(now);
            StatusMessage = $"已重新打开「{item.Title}」";
        }
        else if (item.CanTransitionTo(TodoStatus.Completed))
        {
            item.Complete(now);
            StatusMessage = $"已完成「{item.Title}」";
        }
        else
        {
            StatusMessage = $"无法从 {item.Status} 直接流转到已完成，请先恢复为待处理。";
            return;
        }

        await _repository.UpdateAsync(item).ConfigureAwait(true);
        await RefreshTasksAsync(preserveSelectionId: item.Id).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task SaveSelectedTaskAsync()
    {
        if (SelectedTask is null)
        {
            return;
        }

        DetailErrorMessage = null;
        try
        {
            var item = SelectedTask.Model.Clone();
            var now = _timeProvider.GetUtcNow();

            DateOnly? parsedDueDate = null;
            var clearDueDate = string.IsNullOrWhiteSpace(EditDueDateText);
            if (!clearDueDate)
            {
                if (!DateOnly.TryParseExact(
                        EditDueDateText.Trim(),
                        "yyyy-MM-dd",
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.None,
                        out var date))
                {
                    DetailErrorMessage = "截止日期格式需为 YYYY-MM-DD（例如 2026-12-20），或留空清除。";
                    return;
                }

                parsedDueDate = date;
            }

            var tags = EditTagsText
                .Split([',', '，', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            var targetPriority = Enum.IsDefined(typeof(TodoPriority), EditPriorityIndex)
                ? (TodoPriority)EditPriorityIndex
                : item.Priority;

            item.UpdateDetails(
                now: now,
                title: EditTitle,
                notes: EditNotes,
                priority: targetPriority,
                dueDate: parsedDueDate,
                clearDueDate: clearDueDate,
                tags: tags);

            var targetStatus = Enum.IsDefined(typeof(TodoStatus), EditStatusIndex)
                ? (TodoStatus)EditStatusIndex
                : item.Status;

            if (targetStatus != item.Status)
            {
                item.TransitionTo(targetStatus, now);
            }

            await _repository.UpdateAsync(item).ConfigureAwait(true);
            await RefreshTasksAsync(preserveSelectionId: item.Id).ConfigureAwait(true);
            StatusMessage = $"已保存「{item.Title}」";
        }
        catch (DomainException ex)
        {
            DetailErrorMessage = ex.Message;
        }
    }

    [RelayCommand]
    private void SetEditDueDateOffset(string? offsetText)
    {
        var today = DomainRules.GetLocalToday(_timeProvider);
        if (string.Equals(offsetText, "clear", StringComparison.OrdinalIgnoreCase))
        {
            EditDueDateText = string.Empty;
            return;
        }

        if (int.TryParse(offsetText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var days))
        {
            EditDueDateText = today.AddDays(days).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }
    }

    [RelayCommand]
    private async Task AddSubTaskAsync()
    {
        if (SelectedTask is null || string.IsNullOrWhiteSpace(NewSubTaskTitle))
        {
            return;
        }

        DetailErrorMessage = null;
        try
        {
            var item = SelectedTask.Model.Clone();
            item.AddSubTask(NewSubTaskTitle, _timeProvider.GetUtcNow());
            await _repository.UpdateAsync(item).ConfigureAwait(true);
            NewSubTaskTitle = string.Empty;
            await RefreshTasksAsync(preserveSelectionId: item.Id).ConfigureAwait(true);
        }
        catch (DomainException ex)
        {
            DetailErrorMessage = ex.Message;
        }
    }

    [RelayCommand]
    private async Task ToggleSubTaskAsync(SubTaskItemViewModel? subTask)
    {
        if (SelectedTask is null || subTask is null)
        {
            return;
        }

        var item = SelectedTask.Model.Clone();
        item.ToggleSubTask(subTask.Id, _timeProvider.GetUtcNow());
        await _repository.UpdateAsync(item).ConfigureAwait(true);
        await RefreshTasksAsync(preserveSelectionId: item.Id).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task RemoveSubTaskAsync(SubTaskItemViewModel? subTask)
    {
        if (SelectedTask is null || subTask is null)
        {
            return;
        }

        var item = SelectedTask.Model.Clone();
        item.RemoveSubTask(subTask.Id, _timeProvider.GetUtcNow());
        await _repository.UpdateAsync(item).ConfigureAwait(true);
        await RefreshTasksAsync(preserveSelectionId: item.Id).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task DeleteTaskAsync(TodoItemRowViewModel? row)
    {
        var target = row ?? SelectedTask;
        if (target is null)
        {
            return;
        }

        var deleted = await _repository.DeleteAsync(target.Id).ConfigureAwait(true);
        if (deleted is null)
        {
            return;
        }

        var undoBatch = UndoBatch.ForDeletedTask(deleted, _timeProvider.GetUtcNow());
        _undoService.Push(undoBatch);
        await RefreshTasksAsync().ConfigureAwait(true);
        ShowUndoToast($"已删除「{deleted.Title}」");
        StatusMessage = $"已删除「{deleted.Title}」（可按 Ctrl+Z 撤回）";
    }

    [RelayCommand]
    private async Task UndoLatestAsync()
    {
        var undone = await _undoService.UndoLatestAsync().ConfigureAwait(true);
        if (undone is null)
        {
            StatusMessage = "没有可撤回的操作";
            return;
        }

        DismissUndoToast();
        await RefreshTasksAsync().ConfigureAwait(true);
        StatusMessage = $"已撤回：{undone.Description}";
    }

    [RelayCommand]
    private void DismissUndoToast()
    {
        _toastCts?.Cancel();
        IsUndoToastVisible = false;
    }

    [RelayCommand]
    private async Task ToggleThemeAsync()
    {
        var nextTheme = IsDarkTheme ? AppThemePreference.Light : AppThemePreference.Dark;
        await ApplySettingsAsync(_currentSettings with { Theme = nextTheme }).ConfigureAwait(true);
    }

    [RelayCommand]
    private Task RunSampleOverdueTriageAsync()
    {
        SelectedRightTabIndex = 1;
        AgentPrompt = SamplePromptOverdueTriage;
        return RunAgentPlanAsync();
    }

    [RelayCommand]
    private Task RunSampleSplitComplexTaskAsync()
    {
        SelectedRightTabIndex = 1;
        AgentPrompt = SamplePromptSplitComplex;
        return RunAgentPlanAsync();
    }

    [RelayCommand]
    private async Task RunAgentPlanAsync()
    {
        if (IsAgentRunning)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(AgentPrompt))
        {
            AgentErrorMessage = "请输入规划需求，或点击上方「一键试用示例」。";
            return;
        }

        _agentCts?.Cancel();
        _agentCts?.Dispose();
        _agentCts = new CancellationTokenSource();

        IsAgentRunning = true;
        AgentErrorMessage = null;
        ClearPendingProposal();
        StatusMessage = "AI 规划助手正在通过只读工具分析当前任务...";

        try
        {
            var agent = _agentRunnerFactory.Create(_currentSettings);
            var result = await agent.PlanAsync(AgentPrompt, _agentCts.Token).ConfigureAwait(true);

            PopulateTrace(result.Trace);

            if (!result.Succeeded || result.Plan is null)
            {
                AgentErrorMessage = result.ErrorMessage ?? "生成提案失败。";
                StatusMessage = "AI 规划未能通过校验门禁（未修改任何任务）";
                _logger?.Warning("Agent planning failed: {Error}", AgentErrorMessage);
                return;
            }

            _pendingPlan = result.Plan;
            CurrentPlanSummary = result.Plan.Summary;
            ProposedActions.Clear();
            foreach (var action in result.Plan.Actions)
            {
                ProposedActions.Add(new ProposedActionItemViewModel(action, RecalculateProposalSelection));
            }

            HasPendingPlan = true;
            RecalculateProposalSelection();
            StatusMessage = $"AI 已生成 {result.Plan.Actions.Count} 项变更提案，请审核后点击「确认应用」";
        }
        catch (Exception ex)
        {
            _logger?.Error(ex, "Unexpected error while running planning agent");
            AgentErrorMessage = $"运行异常：{ex.Message}";
            StatusMessage = "AI 规划执行出错";
        }
        finally
        {
            IsAgentRunning = false;
            OnPropertyChanged(nameof(CanApplyProposal));
        }
    }

    [RelayCommand]
    private void CancelAgentPlan()
    {
        _agentCts?.Cancel();
    }

    [RelayCommand]
    private void SelectAllProposals()
    {
        foreach (var item in ProposedActions)
        {
            item.IsSelected = true;
        }
    }

    [RelayCommand]
    private void DeselectAllProposals()
    {
        foreach (var item in ProposedActions)
        {
            item.IsSelected = false;
        }
    }

    [RelayCommand]
    private async Task ApplySelectedProposalsAsync()
    {
        if (_pendingPlan is null)
        {
            return;
        }

        var selectedIds = ProposedActions
            .Where(p => p.IsSelected)
            .Select(p => p.ActionId)
            .ToHashSet();

        if (selectedIds.Count == 0)
        {
            AgentErrorMessage = "请至少勾选 1 项变更再应用。";
            return;
        }

        AgentErrorMessage = null;
        try
        {
            var result = await _repository
                .ApplyPlanAsync(_pendingPlan, selectedIds, _timeProvider.GetUtcNow())
                .ConfigureAwait(true);

            if (!result.UndoBatch.IsEmpty)
            {
                _undoService.Push(result.UndoBatch);
            }

            ClearPendingProposal();
            await RefreshTasksAsync().ConfigureAwait(true);

            var msg = $"已应用 AI 提案（{result.AppliedCount} 项变更）";
            ShowUndoToast(msg);
            StatusMessage = $"{msg} · 可按 Ctrl+Z 一键整批撤回";
        }
        catch (DomainException ex)
        {
            AgentErrorMessage = $"应用失败（已自动回滚整个事务）：{ex.Message}";
            StatusMessage = "AI 提案应用失败，数据库已保持原状";
        }
    }

    [RelayCommand]
    private void DismissProposal()
    {
        ClearPendingProposal();
        StatusMessage = "已放弃本次 AI 变更提案";
    }

    public async Task ApplySettingsAsync(AppSettings newSettings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(newSettings);
        await _settingsStore.SaveAsync(newSettings, cancellationToken).ConfigureAwait(true);
        _currentSettings = await _settingsStore.LoadAsync(cancellationToken).ConfigureAwait(true);
        SyncSettingsToUi(_currentSettings);
        StatusMessage = $"配置已保存（当前模式：{ModeBadgeText}）";
    }

    public SettingsDialogViewModel CreateSettingsDialogViewModel()
    {
        var (_, source) = _settingsStore.ResolveApiKey(_currentSettings);
        return new SettingsDialogViewModel(_currentSettings, source);
    }

    public async Task SaveWindowBoundsAsync(double width, double height, int? posX, int? posY, bool isMaximized)
    {
        var updated = _currentSettings with
        {
            Window = _currentSettings.Window with
            {
                Width = width,
                Height = height,
                PositionX = posX,
                PositionY = posY,
                IsMaximized = isMaximized,
            },
        };

        await _settingsStore.SaveAsync(updated).ConfigureAwait(false);
        _currentSettings = updated;
    }

    public void Dispose()
    {
        _undoService.StateChanged -= OnUndoStateChanged;
        _agentCts?.Cancel();
        _agentCts?.Dispose();
        _toastCts?.Cancel();
        _toastCts?.Dispose();
    }

    partial void OnSelectedViewChanged(TodoViewFilter value)
    {
        OnPropertyChanged(nameof(CurrentViewTitle));
        OnPropertyChanged(nameof(IsInboxSelected));
        OnPropertyChanged(nameof(IsTodaySelected));
        OnPropertyChanged(nameof(IsOverdueSelected));
        OnPropertyChanged(nameof(IsCompletedSelected));
        OnPropertyChanged(nameof(IsArchivedSelected));
    }

    partial void OnSearchTextChanged(string value)
    {
        if (_suppressSearchReload)
        {
            return;
        }

        _ = RefreshTasksAsync();
    }

    partial void OnSelectedTaskChanged(TodoItemRowViewModel? value)
    {
        OnPropertyChanged(nameof(HasSelectedTask));
        DetailErrorMessage = null;
        NewSubTaskTitle = string.Empty;
        EditSubTasks.Clear();

        if (value is null)
        {
            EditTitle = string.Empty;
            EditNotes = string.Empty;
            EditStatusIndex = 0;
            EditPriorityIndex = (int)TodoPriority.Medium;
            EditDueDateText = string.Empty;
            EditTagsText = string.Empty;
            return;
        }

        var item = value.Model;
        EditTitle = item.Title;
        EditNotes = item.Notes;
        EditStatusIndex = (int)item.Status;
        EditPriorityIndex = (int)item.Priority;
        EditDueDateText = item.DueDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? string.Empty;
        EditTagsText = string.Join(", ", item.Tags);

        foreach (var sub in item.SubTasks)
        {
            EditSubTasks.Add(new SubTaskItemViewModel(sub.Id, sub.Title, sub.IsCompleted));
        }
    }

    partial void OnHasPendingPlanChanged(bool value) => OnPropertyChanged(nameof(CanApplyProposal));

    partial void OnSelectedProposalCountChanged(int value)
    {
        OnPropertyChanged(nameof(CanApplyProposal));
        OnPropertyChanged(nameof(ApplyProposalButtonText));
    }

    partial void OnIsDarkThemeChanged(bool value) => OnPropertyChanged(nameof(ThemeToggleLabel));

    public void SetSearchTextWithoutAutoRefresh(string value)
    {
        _suppressSearchReload = true;
        try
        {
            SearchText = value;
        }
        finally
        {
            _suppressSearchReload = false;
        }
    }

    private void SyncSettingsToUi(AppSettings settings)
    {
        ModeBadgeText = _agentRunnerFactory.FormatModeBadge(settings);
        IsDarkTheme = settings.Theme == AppThemePreference.Dark;
        ThemeChanged?.Invoke(this, settings.Theme);
    }

    private void PopulateTrace(AgentTrace trace)
    {
        TraceSteps.Clear();
        foreach (var step in trace.Steps)
        {
            TraceSteps.Add(new TraceStepViewModel(step));
        }

        var tokenPrefix = trace.TokensAreEstimated ? "~" : string.Empty;
        TraceSummaryLine =
            $"{trace.ModeName} · {trace.ModelName} · {trace.TotalDurationMs} ms · 重试 {trace.RetryCount} 次 · Tokens {tokenPrefix}{trace.EstimatedPromptTokens + trace.EstimatedCompletionTokens}";
        HasTrace = true;
    }

    private void ClearPendingProposal()
    {
        _pendingPlan = null;
        CurrentPlanSummary = string.Empty;
        ProposedActions.Clear();
        HasPendingPlan = false;
        SelectedProposalCount = 0;
    }

    private void RecalculateProposalSelection()
    {
        SelectedProposalCount = ProposedActions.Count(p => p.IsSelected);
    }

    private void ShowUndoToast(string message)
    {
        UndoToastMessage = message;
        IsUndoToastVisible = true;

        _toastCts?.Cancel();
        _toastCts?.Dispose();
        var cts = new CancellationTokenSource();
        _toastCts = cts;
        _ = AutoDismissToastAsync(cts);
    }

    private async Task AutoDismissToastAsync(CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(_undoToastDuration, cts.Token).ConfigureAwait(true);
            if (!cts.IsCancellationRequested)
            {
                IsUndoToastVisible = false;
            }
        }
        catch (OperationCanceledException)
        {
            // Replaced or manually dismissed.
        }
    }

    private void OnUndoStateChanged(object? sender, EventArgs e)
    {
        CanUndo = _undoService.CanUndo;
    }
}
