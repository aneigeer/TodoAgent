using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Serilog;
using TodoAgent.Agent.Orchestration;
using TodoAgent.Agent.Speech;
using TodoAgent.Desktop.Messages;
using TodoAgent.Desktop.Services;
using TodoAgent.Domain.Abstractions;
using TodoAgent.Domain.Agent;
using TodoAgent.Domain.Models;
using TodoAgent.Domain.Speech;
using TodoAgent.Domain.Team;
using TodoAgent.Domain.Undo;
using TodoAgent.Domain.Validation;
using TodoAgent.Infrastructure.Persistence;
using TodoAgent.Infrastructure.Settings;
using TodoAgent.Infrastructure.Sync;

namespace TodoAgent.Desktop.ViewModels;

/// <summary>
/// Shell ViewModel coordinating the four domain sub-ViewModels:
/// <see cref="TaskWorkspace"/>, <see cref="Assistant"/>, <see cref="Meeting"/>, and <see cref="Team"/>.
/// </summary>
public sealed partial class MainWindowViewModel : ObservableObject, IDisposable
{
    public const string SamplePromptOverdueTriage = "整理逾期任务并重排今日优先级";
    public const string SamplePromptSplitComplex = "帮我把最复杂的任务拆解为可执行子任务";
    public const string SamplePromptTeamDelegation = "本周完成 TodoAgent 正式发布：包括 Avalonia 前端深浅色走查、SQLite FTS5 性能压测与 AI Agent 回归测试";

    private readonly ITodoRepository _repository;
    private readonly IAgentRunStore? _agentRunStore;
    private readonly IUndoService _undoService;
    private readonly AppSettingsStore _settingsStore;
    private readonly IAgentRunnerFactory _agentRunnerFactory;
    private readonly ISpeechServiceFactory? _speechServiceFactory;
    private readonly IMessenger _messenger;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger? _logger;
    private readonly TimeSpan _undoToastDuration;

    private AppSettings _currentSettings = new();
    private CancellationTokenSource? _toastCts;

    [ObservableProperty]
    private string _title = "TodoAgent";

    [ObservableProperty]
    private string _statusMessage = "就绪";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLibraryVisible))]
    private bool _isAgentSelected;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLibraryVisible))]
    private bool _isCompact;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLibraryVisible))]
    private bool _isLibraryOpen = true;

    [ObservableProperty]
    private bool _isPropertiesOpen;

    [ObservableProperty]
    private bool _isUndoToastVisible;

    [ObservableProperty]
    private string _undoToastMessage = string.Empty;

    [ObservableProperty]
    private bool _canUndo;

    [ObservableProperty]
    private bool _canRedo;

    [ObservableProperty]
    private string _modeBadgeText = "Demo 本地引擎";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ThemeToggleLabel))]
    private bool _isDarkTheme;

    public MainWindowViewModel(
        ITodoRepository repository,
        IUndoService undoService,
        AppSettingsStore settingsStore,
        IAgentRunnerFactory agentRunnerFactory,
        TimeProvider? timeProvider = null,
        ILogger? logger = null,
        TimeSpan? undoToastDuration = null,
        IMeetingAudioRecorder? meetingRecorder = null,
        ISpeechServiceFactory? speechServiceFactory = null,
        LanTeamSyncHost? syncHost = null,
        LanTeamSyncClient? syncClient = null,
        Action<Action>? uiDispatcher = null,
        IMessenger? messenger = null,
        IAgentRunStore? agentRunStore = null)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(undoService);
        ArgumentNullException.ThrowIfNull(settingsStore);
        ArgumentNullException.ThrowIfNull(agentRunnerFactory);

        _repository = repository;
        _agentRunStore = agentRunStore ?? repository as IAgentRunStore;
        _undoService = undoService;
        _settingsStore = settingsStore;
        _agentRunnerFactory = agentRunnerFactory;
        _speechServiceFactory = speechServiceFactory;
        _messenger = messenger ?? new WeakReferenceMessenger();
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger;
        _undoToastDuration = undoToastDuration ?? TimeSpan.FromSeconds(5);

        var dispatcher = uiDispatcher ?? (action => action());
        TaskWorkspace = new TaskWorkspaceViewModel(repository, _timeProvider);
        Assistant = new AssistantPanelViewModel();
        Meeting = new MeetingRecorderViewModel(meetingRecorder, speechServiceFactory, _timeProvider, logger);
        Team = new TeamCollaborationViewModel(repository, syncHost, syncClient, dispatcher, _timeProvider, logger);

        _messenger.Register<MainWindowViewModel, TasksRefreshRequestedMessage>(
            this,
            static (r, m) => _ = r.RefreshTasksAsync(m.PreserveSelectionId));
        _messenger.Register<MainWindowViewModel, StatusMessageChangedMessage>(
            this,
            static (r, m) => r.StatusMessage = m.Message);

        TaskWorkspace.PropertyChanged += OnTaskWorkspacePropertyChanged;
        TaskWorkspace.SearchTextAutoRefreshRequested += OnSearchTextAutoRefreshRequested;
        Assistant.PropertyChanged += OnAssistantPropertyChanged;
        Meeting.PropertyChanged += OnMeetingPropertyChanged;
        Team.PropertyChanged += OnTeamPropertyChanged;
        Team.MemberFilterChanged += OnTeamMemberFilterChanged;
        Team.HostRemoteTaskUpdated += OnHostRemoteTaskUpdated;
        Team.HostRemoteMemberJoined += OnHostRemoteMemberJoined;
        Team.ClientSnapshotApplied += OnClientSnapshotApplied;
        Team.ClientSyncConflictDetected += OnClientSyncConflictDetected;

        _undoService.StateChanged += OnUndoStateChanged;
        CanUndo = _undoService.CanUndo;
        CanRedo = _undoService.CanRedo;
    }

    public event EventHandler<AppThemePreference>? ThemeChanged;

    public TaskWorkspaceViewModel TaskWorkspace { get; }

    public AssistantPanelViewModel Assistant { get; }

    public MeetingRecorderViewModel Meeting { get; }

    public TeamCollaborationViewModel Team { get; }

    public AppSettings CurrentSettings => _currentSettings;

    public bool IsLibraryVisible => IsLibraryOpen && (!IsCompact || !IsAgentSelected);

    public string ThemeToggleLabel => IsDarkTheme ? "切换到浅色模式" : "切换到深色模式";

    public bool IsMeetingBusy =>
        Meeting.IsChangingRecording || Meeting.IsMeetingRecording || Meeting.IsTranscribing || Assistant.IsAgentRunning;

    public bool CanStartAssistantAction => !IsMeetingBusy && !Assistant.HasPendingPlan;

    public async Task InitializeAsync(bool seedIfEmpty = true, CancellationToken cancellationToken = default)
    {
        _currentSettings = await _settingsStore.LoadAsync(cancellationToken).ConfigureAwait(true);
        SyncSettingsToUi(_currentSettings);

        await _repository.InitializeAsync(cancellationToken).ConfigureAwait(true);
        await _undoService.LoadPersistedHistoryAsync(cancellationToken).ConfigureAwait(true);

        if (_agentRunStore is not null)
        {
            await RestorePersistedPendingPlanAsync(_agentRunStore, cancellationToken).ConfigureAwait(true);
        }
        if (seedIfEmpty)
        {
            var today = DomainRules.GetLocalToday(_timeProvider);
            var seeded = await SampleDataSeeder
                .SeedIfEmptyAsync(_repository, today, _timeProvider.GetUtcNow(), cancellationToken)
                .ConfigureAwait(true);
            if (seeded)
            {
                StatusMessage = "已载入示例任务";
            }
        }

        if (Team.IsEnterpriseModeEnabled)
        {
            await RefreshTeamRosterAsync(_currentSettings.Team.ActiveMemberId, cancellationToken).ConfigureAwait(true);
        }

        Team.UpdateSyncStatusIndicators();
        await RefreshTasksAsync(preserveSelectionId: null, cancellationToken).ConfigureAwait(true);
    }

    public Task RefreshTasksAsync(Guid? preserveSelectionId = null, CancellationToken cancellationToken = default) =>
        ReloadTasksAsync(preserveSelectionId, keepDraft: false, cancellationToken);

    private Task ReloadTasksAsync(Guid? preserveSelectionId, bool keepDraft, CancellationToken cancellationToken) =>
        TaskWorkspace.ReloadTasksAsync(
            Team.GetEffectiveAssigneeFilterId(),
            includeUnassigned: Team.IsEnterpriseSubordinate,
            preserveSelectionId,
            keepDraft,
            cancellationToken);

    public async Task RefreshTeamRosterAsync(Guid? preferredActiveMemberId = null, CancellationToken cancellationToken = default)
    {
        await Team.RefreshRosterAsync(_currentSettings, preferredActiveMemberId, cancellationToken).ConfigureAwait(true);
        TaskWorkspace.UpdateAssigneePickerOptions(Team.AssigneePickerOptions);
    }

    public TeamSyncDialogViewModel? CreateTeamSyncDialogViewModel() =>
        Team.CreateDialogViewModel(
            _currentSettings,
            updatedSettings => ApplySettingsAsync(updatedSettings),
            async (_, activeMemberId) =>
            {
                await RefreshTeamRosterAsync(activeMemberId).ConfigureAwait(true);
                await RefreshTasksAsync().ConfigureAwait(true);
            });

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
        return new SettingsDialogViewModel(_currentSettings, source, _speechServiceFactory?.ModelManager);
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

    public void ShowLibrary()
    {
        IsLibraryOpen = true;
        if (IsCompact)
        {
            IsAgentSelected = false;
        }
    }

    public void SetSearchTextWithoutAutoRefresh(string value) =>
        TaskWorkspace.SetSearchTextWithoutAutoRefresh(value);

    public async Task ImportMeetingAudioAsync(string wavFilePath)
    {
        if (string.IsNullOrWhiteSpace(wavFilePath) || !CanStartAssistantAction)
        {
            return;
        }

        IsAgentSelected = true;
        Assistant.AgentErrorMessage = null;
        await TranscribeAndPlanAudioAsync(wavFilePath).ConfigureAwait(true);
    }

    [RelayCommand]
    private void SelectAssistantSection(string section)
    {
        IsAgentSelected = true;
        if (!CanStartAssistantAction || (section == "Team" && !Team.IsEnterpriseLeader))
        {
            return;
        }

        Assistant.AssistantSection = section;
        Assistant.AgentErrorMessage = null;
        Assistant.HasTrace = false;
    }

    [RelayCommand]
    private void ToggleProperties() => IsPropertiesOpen = !IsPropertiesOpen;

    [RelayCommand]
    private void ToggleAgent() => IsAgentSelected = !IsAgentSelected;

    [RelayCommand]
    private void ToggleLibrary()
    {
        if (IsLibraryVisible)
        {
            IsLibraryOpen = false;
        }
        else
        {
            ShowLibrary();
        }
    }

    [RelayCommand]
    private async Task SaveNewNoteAsync()
    {
        TaskWorkspace.NewNoteError = null;
        if (string.IsNullOrWhiteSpace(TaskWorkspace.NewNoteBody) && string.IsNullOrWhiteSpace(TaskWorkspace.NewNoteTitle))
        {
            TaskWorkspace.NewNoteError = "写下标题或正文即可保存。";
            return;
        }

        var title = TaskWorkspace.NewNoteTitle;
        if (string.IsNullOrWhiteSpace(title))
        {
            var firstLine = TaskWorkspace.NewNoteBody.Trim().Split(['\r', '\n'], 2)[0];
            var starts = StringInfo.ParseCombiningCharacters(firstLine);
            title = starts.Length > 36 ? firstLine[..starts[36]] + "…" : firstLine;
        }

        try
        {
            var today = DomainRules.GetLocalToday(_timeProvider);
            var item = TodoItem.Create(
                title,
                _timeProvider.GetUtcNow(),
                notes: TaskWorkspace.NewNoteBody,
                dueDate: TaskWorkspace.IsTodaySelected ? today : null);
            await _repository.AddAsync(item).ConfigureAwait(true);
            ResetPersonalNoteFilter();
            TaskWorkspace.NewNoteTitle = TaskWorkspace.NewNoteBody = string.Empty;
            if (!TaskWorkspace.IsTodaySelected)
            {
                TaskWorkspace.SelectedView = TodoViewFilter.Inbox;
            }

            TaskWorkspace.IsWritingNote = false;
            IsAgentSelected = false;
            await RefreshTasksAsync(item.Id).ConfigureAwait(true);
            StatusMessage = "便签已保存";
        }
        catch (DomainException ex)
        {
            TaskWorkspace.NewNoteError = ex.Message;
        }
    }

    [RelayCommand]
    private Task SelectViewAsync(TodoViewFilter view)
    {
        TaskWorkspace.SelectedView = view;
        return RefreshTasksAsync();
    }

    [RelayCommand]
    private void ClearSearch() => TaskWorkspace.SearchText = string.Empty;

    [RelayCommand]
    private Task FilterByTagAsync(string tag)
    {
        var filter = $"#{tag}";
        TaskWorkspace.SetSearchTextWithoutAutoRefresh(TaskWorkspace.SearchText == filter ? string.Empty : filter);
        return RefreshTasksAsync();
    }

    [RelayCommand]
    private async Task QuickAddTaskAsync()
    {
        if (string.IsNullOrWhiteSpace(TaskWorkspace.QuickAddTitle))
        {
            return;
        }

        try
        {
            var today = DomainRules.GetLocalToday(_timeProvider);
            var priority = Enum.IsDefined(typeof(TodoPriority), TaskWorkspace.QuickAddPriorityIndex)
                ? (TodoPriority)TaskWorkspace.QuickAddPriorityIndex
                : TodoPriority.Medium;

            DateOnly? defaultDueDate = TaskWorkspace.SelectedView == TodoViewFilter.Today ? today : null;
            Guid? defaultAssigneeId = Team.IsEnterpriseSubordinate
                ? Team.ActiveTeamMember?.Id
                : Team.SelectedMemberFilter?.MemberId;
            string? defaultAssigneeName = Team.IsEnterpriseSubordinate
                ? Team.ActiveTeamMember?.Name
                : Team.TeamMembers.FirstOrDefault(m => m.Id == defaultAssigneeId)?.Name;

            var item = TodoItem.Create(
                title: TaskWorkspace.QuickAddTitle,
                now: _timeProvider.GetUtcNow(),
                priority: priority,
                dueDate: defaultDueDate,
                assigneeId: defaultAssigneeId,
                assigneeName: defaultAssigneeName,
                assignedById: Team.IsEnterpriseLeader && defaultAssigneeId is not null ? Team.ActiveTeamMember?.Id : null,
                assignedByName: Team.IsEnterpriseLeader && defaultAssigneeId is not null ? Team.ActiveTeamMember?.Name : null);

            await _repository.AddAsync(item).ConfigureAwait(true);
            var syncErr = await Team.NotifySyncAfterLocalMutationAsync(item).ConfigureAwait(true);
            TaskWorkspace.QuickAddTitle = string.Empty;
            TaskWorkspace.SetSearchTextWithoutAutoRefresh(string.Empty);
            IsAgentSelected = false;

            if (TaskWorkspace.SelectedView is TodoViewFilter.Completed or TodoViewFilter.Archived or TodoViewFilter.Overdue)
            {
                TaskWorkspace.SelectedView = TodoViewFilter.Inbox;
            }

            await RefreshTasksAsync(preserveSelectionId: item.Id).ConfigureAwait(true);
            StatusMessage = syncErr ?? $"已创建任务「{item.Title}」";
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
        string message;
        if (item.Status == TodoStatus.Completed)
        {
            item.Reopen(now);
            message = $"已重新打开「{item.Title}」";
        }
        else if (item.CanTransitionTo(TodoStatus.Completed))
        {
            item.Complete(now);
            message = $"已完成「{item.Title}」";
        }
        else
        {
            StatusMessage = $"无法从 {item.Status} 直接流转到已完成，请先恢复为待处理。";
            return;
        }

        await _repository.UpdateAsync(item).ConfigureAwait(true);
        var syncErr = await Team.NotifySyncAfterLocalMutationAsync(item).ConfigureAwait(true);
        await RefreshTasksAsync(preserveSelectionId: item.Id).ConfigureAwait(true);
        StatusMessage = syncErr ?? message;
    }

    [RelayCommand]
    private async Task SaveSelectedTaskAsync()
    {
        if (TaskWorkspace.SelectedTask is null)
        {
            return;
        }

        TaskWorkspace.DetailErrorMessage = null;
        try
        {
            var item = TaskWorkspace.SelectedTask.Model.Clone();
            var now = _timeProvider.GetUtcNow();

            DateOnly? parsedDueDate = null;
            var clearDueDate = string.IsNullOrWhiteSpace(TaskWorkspace.EditDueDateText);
            if (!clearDueDate)
            {
                if (!DateOnly.TryParseExact(
                        TaskWorkspace.EditDueDateText.Trim(),
                        "yyyy-MM-dd",
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.None,
                        out var date))
                {
                    TaskWorkspace.DetailErrorMessage = "截止日期格式需为 YYYY-MM-DD（例如 2026-12-20），或留空清除。";
                    return;
                }

                parsedDueDate = date;
            }

            var tags = TaskWorkspace.EditTagsText
                .Split([',', '，', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            var targetPriority = Enum.IsDefined(typeof(TodoPriority), TaskWorkspace.EditPriorityIndex)
                ? (TodoPriority)TaskWorkspace.EditPriorityIndex
                : item.Priority;

            item.UpdateDetails(
                now: now,
                title: TaskWorkspace.EditTitle,
                notes: TaskWorkspace.EditNotes,
                priority: targetPriority,
                dueDate: parsedDueDate,
                clearDueDate: clearDueDate,
                tags: tags);

            var targetStatus = Enum.IsDefined(typeof(TodoStatus), TaskWorkspace.EditStatusIndex)
                ? (TodoStatus)TaskWorkspace.EditStatusIndex
                : item.Status;

            if (targetStatus != item.Status)
            {
                item.TransitionTo(targetStatus, now);
            }

            if (Team.IsEnterpriseLeader && TaskWorkspace.EditSelectedAssignee is not null)
            {
                var chosenId = TaskWorkspace.EditSelectedAssignee.MemberId;
                var chosenName = chosenId is null
                    ? null
                    : Team.TeamMembers.FirstOrDefault(m => m.Id == chosenId)?.Name ?? TaskWorkspace.EditSelectedAssignee.DisplayName;
                item.AssignTo(
                    chosenId,
                    chosenName,
                    chosenId is null ? null : Team.ActiveTeamMember?.Id,
                    chosenId is null ? null : Team.ActiveTeamMember?.Name,
                    now);
            }

            await _repository.UpdateAsync(item).ConfigureAwait(true);
            var syncErr = await Team.NotifySyncAfterLocalMutationAsync(item).ConfigureAwait(true);
            await RefreshTasksAsync(preserveSelectionId: item.Id).ConfigureAwait(true);
            StatusMessage = syncErr ?? $"已保存「{item.Title}」";
        }
        catch (DomainException ex)
        {
            TaskWorkspace.DetailErrorMessage = ex.Message;
        }
    }

    [RelayCommand]
    private void SetEditDueDateOffset(string? offsetText) => TaskWorkspace.SetEditDueDateOffset(offsetText);

    [RelayCommand]
    private async Task AddSubTaskAsync()
    {
        if (TaskWorkspace.SelectedTask is null || string.IsNullOrWhiteSpace(TaskWorkspace.NewSubTaskTitle))
        {
            return;
        }

        TaskWorkspace.DetailErrorMessage = null;
        try
        {
            var item = TaskWorkspace.SelectedTask.Model.Clone();
            var title = TaskWorkspace.NewSubTaskTitle;
            item.AddSubTask(title, _timeProvider.GetUtcNow());
            await SaveChecklistAsync(item, addedTitle: title).ConfigureAwait(true);
        }
        catch (DomainException ex)
        {
            TaskWorkspace.DetailErrorMessage = ex.Message;
        }
    }

    [RelayCommand]
    private async Task ToggleSubTaskAsync(SubTaskItemViewModel? subTask)
    {
        if (TaskWorkspace.SelectedTask is null || subTask is null)
        {
            return;
        }

        var item = TaskWorkspace.SelectedTask.Model.Clone();
        item.ToggleSubTask(subTask.Id, _timeProvider.GetUtcNow());
        await SaveChecklistAsync(item).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task RemoveSubTaskAsync(SubTaskItemViewModel? subTask)
    {
        if (TaskWorkspace.SelectedTask is null || subTask is null)
        {
            return;
        }

        var item = TaskWorkspace.SelectedTask.Model.Clone();
        item.RemoveSubTask(subTask.Id, _timeProvider.GetUtcNow());
        await SaveChecklistAsync(item).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task DeleteTaskAsync(TodoItemRowViewModel? row)
    {
        var target = row ?? TaskWorkspace.SelectedTask;
        if (target is null)
        {
            return;
        }

        if (Team.IsEnterpriseSubordinate && target.IsDelegated)
        {
            StatusMessage = $"「{target.Title}」由领导 {target.AssignedByName} 下发，下属不可直接删除";
            return;
        }

        var deleted = await _repository.DeleteAsync(target.Id).ConfigureAwait(true);
        if (deleted is null)
        {
            return;
        }

        Team.NotifyHostDataChanged();
        var undoBatch = UndoBatch.ForDeletedTask(deleted, _timeProvider.GetUtcNow());
        _undoService.Push(undoBatch);
        await RefreshTasksAsync().ConfigureAwait(true);
        ShowUndoToast($"已删除「{deleted.Title}」");
        StatusMessage = $"已删除「{deleted.Title}」（可按 Ctrl+Z 撤回）";
    }

    [RelayCommand]
    private async Task UndoLatestAsync()
    {
        try
        {
            var undone = await _undoService.UndoLatestAsync().ConfigureAwait(true);
            if (undone is null)
            {
                StatusMessage = "没有可撤回的操作";
                return;
            }

            Team.NotifyHostDataChanged();
            DismissUndoToast();
            await RefreshTasksAsync().ConfigureAwait(true);
            StatusMessage = "已撤回上次操作（可按 Ctrl+Y 重做）";
        }
        catch (DomainException ex)
        {
            StatusMessage = ex.Message;
        }
    }

    [RelayCommand]
    private async Task RedoLatestAsync()
    {
        try
        {
            var redone = await _undoService.RedoLatestAsync().ConfigureAwait(true);
            if (redone is null)
            {
                StatusMessage = "没有可重做的操作";
                return;
            }

            Team.NotifyHostDataChanged();
            await RefreshTasksAsync().ConfigureAwait(true);
            StatusMessage = "已重做上次撤回的操作";
        }
        catch (DomainException ex)
        {
            StatusMessage = ex.Message;
        }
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
        if (!CanStartAssistantAction) return Task.CompletedTask;
        IsAgentSelected = true;
        Assistant.AgentPrompt = SamplePromptOverdueTriage;
        return RunAgentPlanAsync();
    }

    [RelayCommand]
    private Task RunSampleSplitComplexTaskAsync()
    {
        if (!CanStartAssistantAction) return Task.CompletedTask;
        IsAgentSelected = true;
        Assistant.AgentPrompt = SamplePromptSplitComplex;
        return RunAgentPlanAsync();
    }

    [RelayCommand]
    private Task RunAgentPlanAsync() => RunPlanAsync(null, null);

    [RelayCommand]
    private Task ExtractChecklistAsync(string? selectedText)
    {
        IsAgentSelected = true;
        if (IsMeetingBusy) return Task.CompletedTask;
        if (!Assistant.HasPendingPlan) Assistant.AssistantSection = "Notes";
        if (TaskWorkspace.SelectedTask is null || Assistant.HasPendingPlan)
        {
            Assistant.AgentErrorMessage = Assistant.HasPendingPlan ? "请先处理下方的提案。" : "请先选择便签。";
            return Task.CompletedTask;
        }

        var source = string.IsNullOrEmpty(selectedText) ? TaskWorkspace.EditNotes : selectedText;
        return RunPlanAsync(TaskWorkspace.SelectedTask.Model, source);
    }

    [RelayCommand]
    private void OpenMeetingPanel()
    {
        if (Meeting.IsMeetingRecording)
        {
            ToggleMeetingRecordingCommand.Execute(null);
            return;
        }

        SelectAssistantSection("Meeting");
    }

    [RelayCommand]
    private async Task ToggleMeetingRecordingAsync()
    {
        IsAgentSelected = true;
        Assistant.AgentErrorMessage = null;

        if (Meeting.IsChangingRecording
            || Meeting.IsTranscribing
            || (!Meeting.IsMeetingRecording && (Assistant.IsAgentRunning || Assistant.HasPendingPlan)))
        {
            return;
        }

        Assistant.AssistantSection = "Meeting";
        if (!Meeting.IsMeetingRecording)
        {
            var (_, error, status) = await Meeting.StartRecordingAsync().ConfigureAwait(true);
            if (error is not null) Assistant.AgentErrorMessage = error;
            if (status is not null) StatusMessage = status;
            return;
        }

        try
        {
            StatusMessage = "正在混音保存 16kHz 会议录音…";
            var captured = await Meeting.StopRecordingAsync().ConfigureAwait(true);
            if (captured is null) return;

            var transcribed = await TranscribeAndPlanAudioAsync(captured.WavFilePath).ConfigureAwait(true);
            if (!transcribed || Assistant.AgentErrorMessage is not null)
            {
                Assistant.AgentErrorMessage = $"{Assistant.AgentErrorMessage}\n录音已保存到 {captured.WavFilePath}".Trim();
            }
        }
        catch (Exception ex)
        {
            Assistant.AgentErrorMessage = $"结束录音或转写失败：{ex.Message}";
            StatusMessage = "会议录音处理失败";
            _logger?.Error(ex, "Failed while stopping/transcribing meeting recording");
        }
    }

    [RelayCommand]
    private async Task RunSampleMeetingDemoAsync()
    {
        if (!CanStartAssistantAction) return;

        IsAgentSelected = true;
        Assistant.AgentErrorMessage = null;
        Assistant.AssistantSection = "Meeting";
        Meeting.MeetingTranscript = DemoSpeechToTextService.SampleMeetingTranscript;
        StatusMessage = "已载入示例会议纪要，正在提取待办行动项…";
        await ExtractTodosFromMeetingAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task ExtractTodosFromMeetingAsync()
    {
        if (!CanStartAssistantAction) return;

        IsAgentSelected = true;
        Assistant.AssistantSection = "Meeting";
        if (string.IsNullOrWhiteSpace(Meeting.MeetingTranscript))
        {
            Assistant.AgentErrorMessage = "请先录制会议、导入 WAV 音频，或点击「示例会议」载入纪要。";
            return;
        }

        var token = Assistant.BeginNewRunToken();
        Assistant.IsAgentRunning = true;
        Assistant.ClearPendingProposal();
        StatusMessage = "正在从会议记录提取可执行待办…";

        try
        {
            var agent = _agentRunnerFactory.Create(_currentSettings);
            var delegatingLeader = Team.IsEnterpriseLeader ? Team.ActiveTeamMember : null;
            var result = await agent
                .PlanMeetingTranscriptAsync(Meeting.MeetingTranscript, token, delegatingLeader: delegatingLeader)
                .ConfigureAwait(true);

            if (Assistant.IsCurrentRunCancelled)
            {
                StatusMessage = "已取消生成";
                return;
            }

            Assistant.PopulateTrace(result.Trace);

            if (!result.Succeeded || result.Plan is null)
            {
                Assistant.AgentErrorMessage = result.ErrorMessage ?? "未能从会议记录提取有效待办。";
                StatusMessage = "本次未修改任何任务";
                return;
            }

            var assignees = Team.IsEnterpriseLeader ? Team.AssigneePickerOptions.ToList() : null;
            Assistant.SetPendingPlan(result.Plan, isChecklistPlan: false, assigneeOptions: assignees);
            StatusMessage = $"已从会议记录提取 {result.Plan.Actions.Count} 条待办，请勾选确认后入库";
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "已取消生成";
        }
        catch (Exception ex)
        {
            _logger?.Error(ex, "Unexpected error while extracting meeting todos");
            Assistant.AgentErrorMessage = $"会议待办提取异常：{ex.Message}";
            StatusMessage = "会议待办提取失败";
        }
        finally
        {
            Assistant.IsAgentRunning = false;
        }
    }

    [RelayCommand]
    private async Task SaveMeetingTranscriptAsNoteAsync()
    {
        if (string.IsNullOrWhiteSpace(Meeting.MeetingTranscript)) return;

        try
        {
            var localNow = _timeProvider.GetLocalNow();
            var title = $"会议纪要 · {localNow:MM-dd HH:mm}";
            var item = TodoItem.Create(
                title: title,
                now: _timeProvider.GetUtcNow(),
                notes: Meeting.MeetingTranscript,
                priority: TodoPriority.Medium,
                dueDate: DomainRules.GetLocalToday(_timeProvider),
                tags: ["meeting"]);

            await _repository.AddAsync(item).ConfigureAwait(true);
            ResetPersonalNoteFilter();
            TaskWorkspace.SelectedView = TodoViewFilter.Inbox;
            await RefreshTasksAsync(preserveSelectionId: item.Id).ConfigureAwait(true);
            StatusMessage = $"已保存会议纪要便签「{item.Title}」";
        }
        catch (DomainException ex)
        {
            Assistant.AgentErrorMessage = ex.Message;
        }
    }

    [RelayCommand]
    private void CancelAgentPlan() => Assistant.CancelCurrentRun();

    [RelayCommand]
    private void SelectAllProposals() => Assistant.SelectAllProposals();

    [RelayCommand]
    private void DeselectAllProposals() => Assistant.DeselectAllProposals();

    [RelayCommand]
    private async Task ToggleEnterpriseModeAsync()
    {
        var nextEnabled = !Team.IsEnterpriseModeEnabled;
        Team.IsEnterpriseModeEnabled = nextEnabled;
        if (nextEnabled)
        {
            await RefreshTeamRosterAsync(_currentSettings.Team.ActiveMemberId).ConfigureAwait(true);
        }
        else
        {
            Team.StopEndpointsAndResetPersona();
            Assistant.CancelCurrentRun();
            Assistant.ClearPendingProposal();
        }

        await ApplySettingsAsync(_currentSettings with
        {
            Team = _currentSettings.Team with
            {
                IsEnterpriseModeEnabled = nextEnabled,
                ActiveMemberId = nextEnabled ? Team.ActiveTeamMember?.Id : _currentSettings.Team.ActiveMemberId,
            },
        }).ConfigureAwait(true);

        await RefreshTasksAsync().ConfigureAwait(true);
        StatusMessage = nextEnabled
            ? Team.ActiveTeamMember is null
                ? "已开启企业协作：请点击左侧「身份与联机设置」填写姓名并验证领导或加入团队"
                : $"已开启企业协作（{Team.ActivePersonaBadge}）"
            : "已切换回安静个人模式";
    }

    [RelayCommand]
    private Task RunSampleTeamDelegationAsync()
    {
        if (!CanStartAssistantAction) return Task.CompletedTask;
        IsAgentSelected = true;
        Team.DelegationGoalPrompt = SamplePromptTeamDelegation;
        return RunTeamDelegationAsync();
    }

    [RelayCommand]
    private async Task RunTeamDelegationAsync()
    {
        if (!CanStartAssistantAction) return;

        IsAgentSelected = true;
        if (!Team.IsEnterpriseLeader || Team.ActiveTeamMember is null)
        {
            Assistant.AgentErrorMessage = "请先开启「企业协作」并切换到「领导」身份后再进行团队任务拆分下发。";
            return;
        }

        Assistant.AssistantSection = "Team";
        if (string.IsNullOrWhiteSpace(Team.DelegationGoalPrompt))
        {
            Assistant.AgentErrorMessage = "请输入团队目标，或试试下方的项目发布分工。";
            return;
        }

        var token = Assistant.BeginNewRunToken();
        Assistant.IsAgentRunning = true;
        Assistant.ClearPendingProposal();
        StatusMessage = "AI 正在读取全员技能与当前任务负载，生成拆分与派发提案…";

        try
        {
            var agent = _agentRunnerFactory.Create(_currentSettings);
            var result = await agent
                .PlanTeamDelegationAsync(Team.DelegationGoalPrompt, Team.ActiveTeamMember, token)
                .ConfigureAwait(true);

            if (Assistant.IsCurrentRunCancelled)
            {
                StatusMessage = "已取消生成";
                return;
            }

            Assistant.PopulateTrace(result.Trace);

            if (!result.Succeeded || result.Plan is null)
            {
                Assistant.AgentErrorMessage = result.ErrorMessage ?? "团队任务拆分失败。";
                StatusMessage = "本次未下发任何任务";
                return;
            }

            Assistant.SetPendingPlan(
                result.Plan,
                isChecklistPlan: false,
                assigneeOptions: Team.AssigneePickerOptions.ToList());
            StatusMessage = $"已生成 {result.Plan.Actions.Count} 条待下发任务，可在卡片内微调指派人后确认下发";
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "已取消生成";
        }
        catch (Exception ex)
        {
            _logger?.Error(ex, "Unexpected error during team delegation");
            Assistant.AgentErrorMessage = $"团队拆分异常：{ex.Message}";
            StatusMessage = "团队拆分执行出错";
        }
        finally
        {
            Assistant.IsAgentRunning = false;
        }
    }

    [RelayCommand]
    private async Task ApplySelectedProposalsAsync()
    {
        var prepared = Assistant.PrepareSelectedPlanForApply(
            TaskWorkspace.SelectedTask?.Id,
            TaskWorkspace.EditNotes,
            Team.IsEnterpriseLeader,
            Team.ActiveTeamMember);
        if (prepared is null)
        {
            return;
        }

        var (effectivePlan, selectedIds, delegatedCount, keepDraft) = prepared.Value;
        Assistant.AgentErrorMessage = null;

        try
        {
            var result = await _repository
                .ApplyPlanAsync(effectivePlan, selectedIds, _timeProvider.GetUtcNow())
                .ConfigureAwait(true);

            Team.NotifyHostDataChanged();

            if (!result.UndoBatch.IsEmpty)
            {
                _undoService.Push(result.UndoBatch);
            }

            Assistant.ClearPendingProposal();
            await ClearPersistedPendingPlanAsync().ConfigureAwait(true);
            await ReloadTasksAsync(null, keepDraft, CancellationToken.None).ConfigureAwait(true);

            var msg = keepDraft
                ? $"已添加 {result.AppliedCount} 条待办"
                : delegatedCount > 0
                    ? $"已下发 {result.AppliedCount} 项团队任务"
                    : $"已应用 AI 提案（{result.AppliedCount} 项变更）";
            ShowUndoToast(msg);
            StatusMessage = Team.IsHostRunning && delegatedCount > 0
                ? $"{msg} · 已实时推送至在线下属端（可按 Ctrl+Z 撤回）"
                : $"{msg} · 可按 Ctrl+Z 一键整批撤回";
        }
        catch (DomainException ex)
        {
            Assistant.AgentErrorMessage = $"应用失败（已自动回滚整个事务）：{ex.Message}";
            StatusMessage = "AI 提案应用失败，数据库已保持原状";
        }
    }

    [RelayCommand]
    private void DismissProposal()
    {
        Assistant.ClearPendingProposal();
        _ = ClearPersistedPendingPlanAsync();
        StatusMessage = "已放弃本次 AI 变更提案";
    }

    public void Dispose()
    {
        _messenger.UnregisterAll(this);
        _undoService.StateChanged -= OnUndoStateChanged;
        TaskWorkspace.PropertyChanged -= OnTaskWorkspacePropertyChanged;
        TaskWorkspace.SearchTextAutoRefreshRequested -= OnSearchTextAutoRefreshRequested;
        Assistant.PropertyChanged -= OnAssistantPropertyChanged;
        Meeting.PropertyChanged -= OnMeetingPropertyChanged;
        Team.PropertyChanged -= OnTeamPropertyChanged;
        Team.MemberFilterChanged -= OnTeamMemberFilterChanged;
        Team.HostRemoteTaskUpdated -= OnHostRemoteTaskUpdated;
        Team.HostRemoteMemberJoined -= OnHostRemoteMemberJoined;
        Team.ClientSnapshotApplied -= OnClientSnapshotApplied;
        Team.ClientSyncConflictDetected -= OnClientSyncConflictDetected;

        Meeting.Dispose();
        Assistant.Dispose();
        Team.Dispose();

        _toastCts?.Cancel();
        _toastCts?.Dispose();
    }

    private async Task<bool> TranscribeAndPlanAudioAsync(string wavFilePath)
    {
        var token = Assistant.BeginNewRunToken();
        Assistant.AssistantSection = "Meeting";
        Assistant.AgentErrorMessage = null;
        StatusMessage = $"正在语音转文字（{Meeting.SpeechEngineBadgeText}）…";

        var (succeeded, error, status) = await Meeting
            .TranscribeAudioAsync(wavFilePath, _currentSettings, token)
            .ConfigureAwait(true);

        StatusMessage = status;
        if (!succeeded)
        {
            if (error is not null) Assistant.AgentErrorMessage = error;
            return false;
        }

        await ExtractTodosFromMeetingAsync().ConfigureAwait(true);
        return true;
    }

    private async Task RunPlanAsync(TodoItem? note, string? source)
    {
        if (!CanStartAssistantAction) return;

        Assistant.AssistantSection = "Notes";
        if (note is null && string.IsNullOrWhiteSpace(Assistant.AgentPrompt))
        {
            Assistant.AgentErrorMessage = "请输入需求，或选择下方的快捷操作。";
            return;
        }

        var token = Assistant.BeginNewRunToken();
        Assistant.IsAgentRunning = true;
        Assistant.ClearPendingProposal();
        var snapshot = TaskWorkspace.EditNotes;
        StatusMessage = note is null ? "正在分析待办…" : "正在从便签提取待办…";

        try
        {
            var agent = _agentRunnerFactory.Create(_currentSettings);
            var result = note is null
                ? await agent.PlanAsync(Assistant.AgentPrompt, token).ConfigureAwait(true)
                : await agent.PlanNoteAsync(note, source ?? string.Empty, token).ConfigureAwait(true);

            if (Assistant.IsCurrentRunCancelled)
            {
                StatusMessage = "已取消生成";
                return;
            }

            Assistant.PopulateTrace(result.Trace);

            if (!result.Succeeded || result.Plan is null)
            {
                Assistant.AgentErrorMessage = result.ErrorMessage ?? "生成提案失败。";
                StatusMessage = "本次未修改任何任务";
                _logger?.Warning("Agent planning failed: {Error}", Assistant.AgentErrorMessage);
                return;
            }

            Assistant.SetPendingPlan(
                result.Plan,
                isChecklistPlan: note is not null,
                checklistTargetId: note?.Id,
                checklistSourceSnapshot: note is null ? null : snapshot);
            if (note is null)
            {
                await PersistPendingPlanAsync(result.Plan, result.Trace).ConfigureAwait(true);
            }

            StatusMessage = note is null
                ? $"有 {result.Plan.Actions.Count} 项变更待确认"
                : $"提取到 {result.Plan.Actions.Count} 条待办，请勾选后添加";
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "已取消生成";
        }
        catch (Exception ex)
        {
            _logger?.Error(ex, "Unexpected error while running planning agent");
            Assistant.AgentErrorMessage = $"运行异常：{ex.Message}";
            StatusMessage = "AI 规划执行出错";
        }
        finally
        {
            Assistant.IsAgentRunning = false;
        }
    }

    private async Task SaveChecklistAsync(TodoItem item, string? addedTitle = null)
    {
        await _repository.UpdateAsync(item).ConfigureAwait(true);
        var syncErr = await Team.NotifySyncAfterLocalMutationAsync(item).ConfigureAwait(true);
        if (TaskWorkspace.SelectedTask?.Id == item.Id && addedTitle == TaskWorkspace.NewSubTaskTitle)
        {
            TaskWorkspace.NewSubTaskTitle = string.Empty;
        }

        await ReloadTasksAsync(null, keepDraft: true, CancellationToken.None).ConfigureAwait(true);
        if (syncErr is not null) StatusMessage = syncErr;
    }

    private void ResetPersonalNoteFilter()
    {
        TaskWorkspace.SetSearchTextWithoutAutoRefresh(string.Empty);
        Team.ResetPersonalFilter();
    }

    private void SyncSettingsToUi(AppSettings settings)
    {
        ModeBadgeText = _agentRunnerFactory.FormatModeBadge(settings);
        Meeting.SyncSettings(settings);
        Team.IsEnterpriseModeEnabled = settings.Team.IsEnterpriseModeEnabled;
        IsDarkTheme = settings.Theme == AppThemePreference.Dark;
        ThemeChanged?.Invoke(this, settings.Theme);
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
        CanRedo = _undoService.CanRedo;
    }

    private async Task PersistPendingPlanAsync(AgentActionPlan plan, AgentTrace trace)
    {
        if (_agentRunStore is null)
        {
            return;
        }

        try
        {
            var opts = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            await _agentRunStore.SavePendingAgentRunAsync(
                plan.PlanId,
                JsonSerializer.Serialize(plan, opts),
                JsonSerializer.Serialize(trace, opts),
                _timeProvider.GetUtcNow()).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _logger?.Debug(ex, "Failed to persist pending agent plan");
        }
    }

    private async Task ClearPersistedPendingPlanAsync()
    {
        if (_agentRunStore is null)
        {
            return;
        }

        try
        {
            await _agentRunStore.ClearPendingAgentRunsAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _logger?.Debug(ex, "Failed to clear persisted pending agent plan");
        }
    }

    private async Task RestorePersistedPendingPlanAsync(IAgentRunStore runStore, CancellationToken cancellationToken)
    {
        try
        {
            var persisted = await runStore.LoadLatestPendingAgentRunAsync(cancellationToken).ConfigureAwait(true);
            if (persisted is null)
            {
                return;
            }

            var opts = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            var plan = JsonSerializer.Deserialize<AgentActionPlan>(persisted.Value.PlanJson, opts);
            var trace = JsonSerializer.Deserialize<AgentTrace>(persisted.Value.TraceJson, opts);
            if (plan is not null && plan.Actions.Count > 0)
            {
                Assistant.SetPendingPlan(plan);
                if (trace is not null)
                {
                    Assistant.PopulateTrace(trace);
                }

                StatusMessage = $"已恢复上次未确认的 AI 提案（{plan.Actions.Count} 项变更）";
            }
        }
        catch (Exception ex)
        {
            _logger?.Debug(ex, "Failed to restore persisted pending agent plan");
        }
    }

    private void OnSearchTextAutoRefreshRequested(object? sender, EventArgs e) =>
        _messenger.Send(new TasksRefreshRequestedMessage());

    private void OnTeamMemberFilterChanged(object? sender, EventArgs e) =>
        _messenger.Send(new TasksRefreshRequestedMessage());

    private void OnHostRemoteTaskUpdated(object? sender, RemoteTaskUpdatedEventArgs e)
    {
        _ = RefreshTasksAsync();
        StatusMessage = $"📡 {e.ActorName} 更新了「{e.TaskTitle}」（{e.Status}）";
    }

    private void OnHostRemoteMemberJoined(object? sender, RemoteMemberJoinedEventArgs e)
    {
        _ = RefreshTeamRosterAsync();
        StatusMessage = $"👋 新下属成员「{e.MemberName}」已通过局域网加入团队";
    }

    private void OnClientSnapshotApplied(object? sender, SyncAppliedEventArgs e) =>
        _ = HandleRemoteSnapshotOnUiAsync(e);

    private void OnClientSyncConflictDetected(object? sender, SyncConflictEventArgs e) =>
        StatusMessage = $"⚠ 同步冲突提示：{e.Message}";

    private async Task HandleRemoteSnapshotOnUiAsync(SyncAppliedEventArgs e)
    {
        await RefreshTeamRosterAsync(Team.ConnectedClientMemberId).ConfigureAwait(true);
        await RefreshTasksAsync().ConfigureAwait(true);

        if (e.NewlyDelegatedTitles.Count > 0)
        {
            var preview = e.NewlyDelegatedTitles[0];
            StatusMessage = e.NewlyDelegatedTitles.Count == 1
                ? $"📩 收到领导新派发任务：「{preview}」"
                : $"📩 收到领导下发的 {e.NewlyDelegatedTitles.Count} 条新任务（含「{preview}」）";
        }
        else if (e.AddedCount > 0 || e.UpdatedCount > 0)
        {
            StatusMessage = $"📡 已同步领导端最新变更（+{e.AddedCount} / ~{e.UpdatedCount}）";
        }
    }
}
