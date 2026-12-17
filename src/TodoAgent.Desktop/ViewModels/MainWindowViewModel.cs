using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Serilog;
using TodoAgent.Agent.Orchestration;
using TodoAgent.Agent.Speech;
using TodoAgent.Desktop.Services;
using TodoAgent.Domain.Abstractions;
using TodoAgent.Domain.Agent;
using TodoAgent.Domain.Models;
using TodoAgent.Domain.Speech;
using TodoAgent.Domain.Team;
using TodoAgent.Domain.Undo;
using TodoAgent.Domain.Validation;
using TodoAgent.Infrastructure.Audio;
using TodoAgent.Infrastructure.Persistence;
using TodoAgent.Infrastructure.Settings;
using TodoAgent.Infrastructure.Sync;

namespace TodoAgent.Desktop.ViewModels;

public sealed partial class MainWindowViewModel : ObservableObject, IDisposable
{
    public const string SamplePromptOverdueTriage = "整理逾期任务并重排今日优先级";
    public const string SamplePromptSplitComplex = "帮我把最复杂的任务拆解为可执行子任务";
    public const string SamplePromptTeamDelegation = "本周完成 TodoAgent 正式发布：包括 Avalonia 前端深浅色走查、SQLite FTS5 性能压测与 AI Agent 回归测试";

    private readonly ITodoRepository _repository;
    private readonly IUndoService _undoService;
    private readonly AppSettingsStore _settingsStore;
    private readonly IAgentRunnerFactory _agentRunnerFactory;
    private readonly IMeetingAudioRecorder? _meetingRecorder;
    private readonly ISpeechServiceFactory? _speechServiceFactory;
    private readonly LanTeamSyncHost? _syncHost;
    private readonly LanTeamSyncClient? _syncClient;
    private readonly Action<Action> _uiDispatcher;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger? _logger;
    private readonly TimeSpan _undoToastDuration;

    private AppSettings _currentSettings = new();
    private AgentActionPlan? _pendingPlan;
    private CancellationTokenSource? _agentCts;
    private CancellationTokenSource? _toastCts;
    private CancellationTokenSource? _recordingTimerCts;
    private DateTimeOffset _recordingStartedUtc;
    private bool _suppressSearchReload;
    private int _refreshVersion;
    private readonly Dictionary<Guid, NoteDraft> _noteDrafts = [];

    private sealed record NoteDraft(string OriginalTitle, string OriginalNotes, string Title, string Notes);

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
    [NotifyPropertyChangedFor(nameof(HasUnsavedText))]
    private TodoItemRowViewModel? _selectedTask;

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
    private bool _isWritingNote;

    [ObservableProperty]
    private string _newNoteTitle = string.Empty;

    [ObservableProperty]
    private string _newNoteBody = string.Empty;

    [ObservableProperty]
    private string? _newNoteError;

    [ObservableProperty]
    private bool _isChecklistPlan;

    private Guid? _checklistTarget;
    private string? _checklistSource;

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
    [NotifyPropertyChangedFor(nameof(HasUnsavedText))]
    private string _editTitle = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NoteCharacterCount))]
    [NotifyPropertyChangedFor(nameof(HasUnsavedText))]
    private string _editNotes = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PropertySummary))]
    private int _editStatusIndex;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PropertySummary))]
    private int _editPriorityIndex = (int)TodoPriority.Medium;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PropertySummary))]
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
    [NotifyPropertyChangedFor(nameof(IsMeetingBusy))]
    [NotifyPropertyChangedFor(nameof(CanStartAssistantAction))]
    private bool _isAgentRunning;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMeetingBusy))]
    [NotifyPropertyChangedFor(nameof(CanStartAssistantAction))]
    private bool _isChangingRecording;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotesSection))]
    [NotifyPropertyChangedFor(nameof(IsMeetingSection))]
    [NotifyPropertyChangedFor(nameof(IsTeamSection))]
    private string _assistantSection = "Notes";

    public bool IsNotesSection => AssistantSection == "Notes";
    public bool IsMeetingSection => AssistantSection == "Meeting";
    public bool IsTeamSection => AssistantSection == "Team";

    [RelayCommand]
    private void SelectAssistantSection(string section)
    {
        IsAgentSelected = true;
        if (!CanStartAssistantAction || (section == "Team" && !IsEnterpriseLeader)) return;
        AssistantSection = section;
        AgentErrorMessage = null;
        HasTrace = false;
    }

    partial void OnIsLeaderUnlockedChanged(bool value)
    {
        if (!value && IsTeamSection) AssistantSection = "Notes";
    }

    [ObservableProperty]
    private string? _agentErrorMessage;

    [ObservableProperty]
    private string _currentPlanSummary = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStartAssistantAction))]
    private bool _hasPendingPlan;

    [ObservableProperty]
    private int _selectedProposalCount;

    [ObservableProperty]
    private bool _hasTrace;

    [ObservableProperty]
    private string _traceSummaryLine = string.Empty;

    // Meeting audio recording & ASR transcription
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MeetingRecordButtonText))]
    [NotifyPropertyChangedFor(nameof(IsMeetingBusy))]
    [NotifyPropertyChangedFor(nameof(CanStartAssistantAction))]
    [NotifyPropertyChangedFor(nameof(MeetingToolbarLabel))]
    private bool _isMeetingRecording;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MeetingRecordButtonText))]
    [NotifyPropertyChangedFor(nameof(IsMeetingBusy))]
    [NotifyPropertyChangedFor(nameof(CanStartAssistantAction))]
    private bool _isTranscribing;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MeetingRecordButtonText))]
    [NotifyPropertyChangedFor(nameof(MeetingToolbarLabel))]
    private string _recordingDurationDisplay = "00:00";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RecordingSourceLabel))]
    private int _meetingCaptureSourceIndex;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMeetingTranscript))]
    private string _meetingTranscript = string.Empty;

    [ObservableProperty]
    private string _speechEngineBadgeText = "未配置转写";

    // Enterprise / Team delegation & LAN sync state
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEnterpriseLeader))]
    [NotifyPropertyChangedFor(nameof(IsEnterpriseSubordinate))]
    [NotifyPropertyChangedFor(nameof(IsCurrentUserLeader))]
    [NotifyPropertyChangedFor(nameof(EnterpriseModeToggleText))]
    private bool _isEnterpriseModeEnabled;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEnterpriseLeader))]
    [NotifyPropertyChangedFor(nameof(IsEnterpriseSubordinate))]
    [NotifyPropertyChangedFor(nameof(IsCurrentUserLeader))]
    [NotifyPropertyChangedFor(nameof(ActivePersonaBadge))]
    private TeamMember? _activeTeamMember;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEnterpriseLeader))]
    [NotifyPropertyChangedFor(nameof(IsCurrentUserLeader))]
    [NotifyPropertyChangedFor(nameof(ActivePersonaBadge))]
    private bool _isLeaderUnlocked;

    [ObservableProperty]
    private AssigneeOptionViewModel? _selectedMemberFilter;

    [ObservableProperty]
    private AssigneeOptionViewModel? _editSelectedAssignee;

    [ObservableProperty]
    private string _delegationGoalPrompt = string.Empty;

    [ObservableProperty]
    private string _syncStatusBadge = "单机模式";

    [ObservableProperty]
    private bool _isSyncActive;

    private bool _suppressTeamSelectionEvents;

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
        Action<Action>? uiDispatcher = null)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(undoService);
        ArgumentNullException.ThrowIfNull(settingsStore);
        ArgumentNullException.ThrowIfNull(agentRunnerFactory);

        _repository = repository;
        _undoService = undoService;
        _settingsStore = settingsStore;
        _agentRunnerFactory = agentRunnerFactory;
        _meetingRecorder = meetingRecorder;
        _speechServiceFactory = speechServiceFactory;
        _syncHost = syncHost;
        _syncClient = syncClient;
        _uiDispatcher = uiDispatcher ?? (action => action());
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger;
        _undoToastDuration = undoToastDuration ?? TimeSpan.FromSeconds(5);

        _undoService.StateChanged += OnUndoStateChanged;
        if (_syncHost is not null)
        {
            _syncHost.RemoteTaskUpdated += OnRemoteTaskUpdated;
            _syncHost.RemoteMemberJoined += OnRemoteMemberJoined;
        }

        if (_syncClient is not null)
        {
            _syncClient.SnapshotApplied += OnRemoteSnapshotApplied;
        }

        CanUndo = _undoService.CanUndo;
    }

    public event EventHandler<AppThemePreference>? ThemeChanged;

    public ObservableCollection<TodoItemRowViewModel> Tasks { get; } = [];

    public ObservableCollection<SubTaskItemViewModel> EditSubTasks { get; } = [];

    public ObservableCollection<ProposedActionItemViewModel> ProposedActions { get; } = [];

    public ObservableCollection<TraceStepViewModel> TraceSteps { get; } = [];

    public ObservableCollection<TeamMember> TeamMembers { get; } = [];

    public ObservableCollection<AssigneeOptionViewModel> MemberFilterOptions { get; } = [];

    public ObservableCollection<AssigneeOptionViewModel> AssigneePickerOptions { get; } = [];

    public bool IsCurrentUserLeader => !IsEnterpriseModeEnabled || IsEnterpriseLeader;

    public bool IsEnterpriseLeader => IsEnterpriseModeEnabled && IsLeaderUnlocked && ActiveTeamMember?.IsLeader == true;

    public bool IsEnterpriseSubordinate => IsEnterpriseModeEnabled && ActiveTeamMember is { IsLeader: false };

    public string EnterpriseModeToggleText => IsEnterpriseModeEnabled ? "企业协作：已开启" : "开启企业协作";

    public string ActivePersonaBadge
    {
        get
        {
            if (!IsEnterpriseModeEnabled)
            {
                return "个人模式";
            }

            if (ActiveTeamMember is null)
            {
                return "未设置身份（请点击配置）";
            }

            if (ActiveTeamMember.IsLeader)
            {
                return IsLeaderUnlocked
                    ? $"👑 {ActiveTeamMember.Name} · 已验证领导"
                    : $"🔒 {ActiveTeamMember.Name} · 口令已锁定";
            }

            return $"👤 {ActiveTeamMember.Name} · 下属";
        }
    }

    public AppSettings CurrentSettings => _currentSettings;

    public bool HasSelectedTask => SelectedTask is not null;

    public bool HasUnsavedText => SelectedTask is { } task && (EditTitle != task.Title || EditNotes != task.Notes);

    public bool IsLibraryVisible => IsLibraryOpen && (!IsCompact || !IsAgentSelected);

    public int NoteCharacterCount => (EditNotes ?? string.Empty).EnumerateRunes()
        .Count(r => !System.Text.Rune.IsWhiteSpace(r));

    public string PropertySummary
    {
        get
        {
            var status = (TodoStatus)EditStatusIndex switch
            {
                TodoStatus.InProgress => "进行中",
                TodoStatus.Completed => "已完成",
                TodoStatus.Archived => "已归档",
                _ => "待处理",
            };
            var priority = (TodoPriority)EditPriorityIndex switch
            {
                TodoPriority.Low => "低优先级",
                TodoPriority.High => "高优先级",
                TodoPriority.Urgent => "紧急",
                _ => "中优先级",
            };
            var date = string.IsNullOrWhiteSpace(EditDueDateText) ? "无截止日期" : $"{EditDueDateText} 截止";
            return $"{status}   ·   {priority}   ·   {date}";
        }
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

    public void ShowLibrary()
    {
        IsLibraryOpen = true;
        if (IsCompact)
        {
            IsAgentSelected = false;
        }
    }

    [RelayCommand]
    private async Task SaveNewNoteAsync()
    {
        NewNoteError = null;
        if (string.IsNullOrWhiteSpace(NewNoteBody) && string.IsNullOrWhiteSpace(NewNoteTitle))
        {
            NewNoteError = "写下标题或正文即可保存。";
            return;
        }

        var title = NewNoteTitle;
        if (string.IsNullOrWhiteSpace(title))
        {
            var firstLine = NewNoteBody.Trim().Split(['\r', '\n'], 2)[0];
            var starts = StringInfo.ParseCombiningCharacters(firstLine);
            title = starts.Length > 36 ? firstLine[..starts[36]] + "…" : firstLine;
        }

        try
        {
            var today = DomainRules.GetLocalToday(_timeProvider);
            var item = TodoItem.Create(title, _timeProvider.GetUtcNow(), notes: NewNoteBody,
                dueDate: IsTodaySelected ? today : null);
            await _repository.AddAsync(item).ConfigureAwait(true);
            ResetPersonalNoteFilter();
            NewNoteTitle = NewNoteBody = string.Empty;
            if (!IsTodaySelected)
            {
                SelectedView = TodoViewFilter.Inbox;
            }

            IsWritingNote = false;
            IsAgentSelected = false;
            await RefreshTasksAsync(item.Id).ConfigureAwait(true);
            StatusMessage = "便签已保存";
        }
        catch (DomainException ex)
        {
            NewNoteError = ex.Message;
        }
    }

    private void ResetPersonalNoteFilter()
    {
        SetSearchTextWithoutAutoRefresh(string.Empty);
        if (SelectedMemberFilter?.MemberId is not null)
        {
            SelectedMemberFilter = MemberFilterOptions.FirstOrDefault(option => option.MemberId is null);
        }
    }

    public bool HasVisibleTags => Tasks.Any(t => t.HasTags);

    public IReadOnlyList<string> VisibleTags => Tasks.SelectMany(t => t.Tags)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Order(StringComparer.OrdinalIgnoreCase)
        .ToArray();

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

    public string ApplyProposalButtonText => IsChecklistPlan
        ? $"添加到清单 ({SelectedProposalCount})"
        : $"确认应用 ({SelectedProposalCount})";

    public string ThemeToggleLabel => IsDarkTheme ? "切换到浅色模式" : "切换到深色模式";

    public bool HasMeetingTranscript => !string.IsNullOrWhiteSpace(MeetingTranscript);

    public string RecordingSourceLabel => (AudioCaptureSource)MeetingCaptureSourceIndex switch
    {
        AudioCaptureSource.SystemAudioOnly => "系统声音",
        AudioCaptureSource.MicrophoneOnly => "麦克风",
        _ => "系统声音和麦克风",
    };

    public bool CanStartAssistantAction => !IsMeetingBusy && !HasPendingPlan;

    public bool IsMeetingBusy => IsChangingRecording || IsMeetingRecording || IsTranscribing || IsAgentRunning;

    public string MeetingRecordButtonText => IsMeetingRecording
        ? $"停止录音  {RecordingDurationDisplay}"
        : IsTranscribing
            ? "正在语音转文字…"
            : "开始会议录音";

    public string MeetingToolbarLabel => IsMeetingRecording
        ? $"停止 {RecordingDurationDisplay}"
        : "会议录音";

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
                StatusMessage = "已载入示例任务";
            }
        }

        if (IsEnterpriseModeEnabled)
        {
            await RefreshTeamRosterAsync(_currentSettings.Team.ActiveMemberId, cancellationToken).ConfigureAwait(true);
        }

        UpdateSyncStatusIndicators();
        await RefreshTasksAsync(preserveSelectionId: null, cancellationToken).ConfigureAwait(true);
    }

    public Task RefreshTasksAsync(Guid? preserveSelectionId = null, CancellationToken cancellationToken = default)
        => ReloadTasksAsync(preserveSelectionId, keepDraft: false, cancellationToken);

    private async Task ReloadTasksAsync(Guid? preserveSelectionId, bool keepDraft, CancellationToken cancellationToken)
    {
        var version = ++_refreshVersion;
        var today = DomainRules.GetLocalToday(_timeProvider);
        var search = SearchText?.Trim() ?? string.Empty;
        var effectiveAssigneeId = GetEffectiveAssigneeFilterId();
        var query = search.StartsWith('#') && search.Length > 1
            ? new TodoQuery(view: SelectedView, tag: search, assigneeId: effectiveAssigneeId)
            : new TodoQuery(view: SelectedView, searchText: search, assigneeId: effectiveAssigneeId);

        query = query with { IncludeUnassigned = IsEnterpriseSubordinate };
        var items = await _repository.QueryAsync(query, today, cancellationToken).ConfigureAwait(true);
        var summary = await _repository
            .GetWorkloadSummaryAsync(today, effectiveAssigneeId, cancellationToken, query.IncludeUnassigned)
            .ConfigureAwait(true);
        if (version != _refreshVersion)
        {
            return;
        }

        InboxCount = summary.TotalActiveCount;
        TodayCount = summary.DueTodayCount;
        OverdueCount = summary.OverdueCount;
        CompletedCount = summary.CompletedCount;
        ArchivedCount = summary.ArchivedCount;

        // Clearing the bound list can also clear SelectedTask and its editor synchronously.
        var previousId = SelectedTask?.Id;
        var targetSelectId = preserveSelectionId ?? previousId;
        var draft = (EditTitle, EditNotes, EditPriorityIndex, EditStatusIndex, EditDueDateText, EditTagsText, NewSubTaskTitle);

        Tasks.Clear();
        foreach (var item in items)
        {
            Tasks.Add(new TodoItemRowViewModel(item, today));
        }

        OnPropertyChanged(nameof(IsTaskListEmpty));
        OnPropertyChanged(nameof(VisibleTags));
        OnPropertyChanged(nameof(HasVisibleTags));

        SelectedTask = Tasks.FirstOrDefault(t => t.Id == targetSelectId) ?? Tasks.FirstOrDefault();
        if (keepDraft && previousId.HasValue && previousId == SelectedTask?.Id)
        {
            (EditTitle, EditNotes, EditPriorityIndex, EditStatusIndex, EditDueDateText, EditTagsText, NewSubTaskTitle) = draft;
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
    private Task FilterByTagAsync(string tag)
    {
        var filter = $"#{tag}";
        SetSearchTextWithoutAutoRefresh(SearchText == filter ? string.Empty : filter);
        return RefreshTasksAsync();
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
            Guid? defaultAssigneeId = IsEnterpriseSubordinate
                ? ActiveTeamMember?.Id
                : SelectedMemberFilter?.MemberId;
            string? defaultAssigneeName = IsEnterpriseSubordinate
                ? ActiveTeamMember?.Name
                : TeamMembers.FirstOrDefault(m => m.Id == defaultAssigneeId)?.Name;

            var item = TodoItem.Create(
                title: QuickAddTitle,
                now: _timeProvider.GetUtcNow(),
                priority: priority,
                dueDate: defaultDueDate,
                assigneeId: defaultAssigneeId,
                assigneeName: defaultAssigneeName,
                assignedById: IsEnterpriseLeader && defaultAssigneeId is not null ? ActiveTeamMember?.Id : null,
                assignedByName: IsEnterpriseLeader && defaultAssigneeId is not null ? ActiveTeamMember?.Name : null);

            await _repository.AddAsync(item).ConfigureAwait(true);
            await NotifySyncAfterLocalMutationAsync(item).ConfigureAwait(true);
            QuickAddTitle = string.Empty;
            SetSearchTextWithoutAutoRefresh(string.Empty);
            IsAgentSelected = false;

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
        await NotifySyncAfterLocalMutationAsync(item).ConfigureAwait(true);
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

            if (IsEnterpriseLeader && EditSelectedAssignee is not null)
            {
                var chosenId = EditSelectedAssignee.MemberId;
                var chosenName = chosenId is null
                    ? null
                    : TeamMembers.FirstOrDefault(m => m.Id == chosenId)?.Name ?? EditSelectedAssignee.DisplayName;
                item.AssignTo(
                    chosenId,
                    chosenName,
                    chosenId is null ? null : ActiveTeamMember?.Id,
                    chosenId is null ? null : ActiveTeamMember?.Name,
                    now);
            }

            await _repository.UpdateAsync(item).ConfigureAwait(true);
            await NotifySyncAfterLocalMutationAsync(item).ConfigureAwait(true);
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
            await SaveChecklistAsync(item, addedTitle: NewSubTaskTitle).ConfigureAwait(true);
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
        await SaveChecklistAsync(item).ConfigureAwait(true);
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
        await SaveChecklistAsync(item).ConfigureAwait(true);
    }

    private async Task SaveChecklistAsync(TodoItem item, string? addedTitle = null)
    {
        await _repository.UpdateAsync(item).ConfigureAwait(true);
        await NotifySyncAfterLocalMutationAsync(item).ConfigureAwait(true);
        if (SelectedTask?.Id == item.Id && addedTitle == NewSubTaskTitle)
        {
            NewSubTaskTitle = string.Empty;
        }

        await ReloadTasksAsync(null, keepDraft: true, CancellationToken.None).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task DeleteTaskAsync(TodoItemRowViewModel? row)
    {
        var target = row ?? SelectedTask;
        if (target is null)
        {
            return;
        }

        if (IsEnterpriseSubordinate && target.IsDelegated)
        {
            StatusMessage = $"「{target.Title}」由领导 {target.AssignedByName} 下发，下属不可直接删除";
            return;
        }

        var deleted = await _repository.DeleteAsync(target.Id).ConfigureAwait(true);
        if (deleted is null)
        {
            return;
        }

        if (IsEnterpriseModeEnabled) _syncHost?.NotifyLocalDataChanged();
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

        if (IsEnterpriseModeEnabled) _syncHost?.NotifyLocalDataChanged();
        DismissUndoToast();
        await RefreshTasksAsync().ConfigureAwait(true);
        StatusMessage = "已撤回上次操作";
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
        AgentPrompt = SamplePromptOverdueTriage;
        return RunAgentPlanAsync();
    }

    [RelayCommand]
    private Task RunSampleSplitComplexTaskAsync()
    {
        if (!CanStartAssistantAction) return Task.CompletedTask;
        IsAgentSelected = true;
        AgentPrompt = SamplePromptSplitComplex;
        return RunAgentPlanAsync();
    }

    [RelayCommand]
    private Task RunAgentPlanAsync() => RunPlanAsync(null, null);

    [RelayCommand]
    private Task ExtractChecklistAsync(string? selectedText)
    {
        IsAgentSelected = true;
        if (IsMeetingBusy) return Task.CompletedTask;
        if (!HasPendingPlan) AssistantSection = "Notes";
        if (SelectedTask is null || HasPendingPlan)
        {
            AgentErrorMessage = HasPendingPlan ? "请先处理下方的提案。" : "请先选择便签。";
            return Task.CompletedTask;
        }

        var source = string.IsNullOrEmpty(selectedText) ? EditNotes : selectedText;
        return RunPlanAsync(SelectedTask.Model, source);
    }

    [RelayCommand]
    private void OpenMeetingPanel()
    {
        if (IsMeetingRecording)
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
        AgentErrorMessage = null;

        if (IsChangingRecording || IsTranscribing || (!IsMeetingRecording && (IsAgentRunning || HasPendingPlan)))
        {
            return;
        }

        AssistantSection = "Meeting";
        if (!IsMeetingRecording)
        {
            if (_meetingRecorder is null || !_meetingRecorder.IsSupported)
            {
                AgentErrorMessage = _meetingRecorder?.PlatformNote
                    ?? "当前环境未启用系统录音设备，可点击「导入 WAV」或「示例会议」体验自动转写与待办提取。";
                return;
            }

            try
            {
                var source = Enum.IsDefined(typeof(AudioCaptureSource), MeetingCaptureSourceIndex)
                    ? (AudioCaptureSource)MeetingCaptureSourceIndex
                    : AudioCaptureSource.SystemAndMicrophone;

                IsChangingRecording = true;
                await _meetingRecorder.StartRecordingAsync(source).ConfigureAwait(true);
                _recordingStartedUtc = _timeProvider.GetUtcNow();
                RecordingDurationDisplay = "00:00";
                IsMeetingRecording = true;
                StartRecordingTimer();
                StatusMessage = "正在录音，点击停止后保存音频并尝试转写";
            }
            catch (Exception ex)
            {
                IsMeetingRecording = false;
                AgentErrorMessage = $"无法启动录音：{ex.Message}";
                StatusMessage = "启动会议录音失败";
                _logger?.Warning(ex, "Failed to start meeting audio recording");
            }
            finally
            {
                IsChangingRecording = false;
            }

            return;
        }

        IsChangingRecording = true;
        StopRecordingTimer();
        IsMeetingRecording = false;

        if (_meetingRecorder is null)
        {
            IsChangingRecording = false;
            return;
        }

        try
        {
            StatusMessage = "正在混音保存 16kHz 会议录音…";
            var captured = await _meetingRecorder.StopRecordingAsync().ConfigureAwait(true);
            IsChangingRecording = false;
            var transcribed = await TranscribeAndPlanAudioAsync(captured.WavFilePath).ConfigureAwait(true);
            if (!transcribed || AgentErrorMessage is not null)
            {
                AgentErrorMessage = $"{AgentErrorMessage}\n录音已保存到 {captured.WavFilePath}".Trim();
            }
        }
        catch (Exception ex)
        {
            AgentErrorMessage = $"结束录音或转写失败：{ex.Message}";
            StatusMessage = "会议录音处理失败";
            _logger?.Error(ex, "Failed while stopping/transcribing meeting recording");
        }
        finally
        {
            IsChangingRecording = false;
        }
    }

    public async Task ImportMeetingAudioAsync(string wavFilePath)
    {
        if (string.IsNullOrWhiteSpace(wavFilePath) || !CanStartAssistantAction)
        {
            return;
        }

        IsAgentSelected = true;
        AgentErrorMessage = null;
        await TranscribeAndPlanAudioAsync(wavFilePath).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task RunSampleMeetingDemoAsync()
    {
        if (!CanStartAssistantAction)
        {
            return;
        }

        IsAgentSelected = true;
        AgentErrorMessage = null;
        AssistantSection = "Meeting";
        MeetingTranscript = DemoSpeechToTextService.SampleMeetingTranscript;
        StatusMessage = "已载入示例会议纪要，正在提取待办行动项…";
        await ExtractTodosFromMeetingAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task ExtractTodosFromMeetingAsync()
    {
        if (!CanStartAssistantAction)
        {
            return;
        }

        IsAgentSelected = true;
        AssistantSection = "Meeting";
        if (string.IsNullOrWhiteSpace(MeetingTranscript))
        {
            AgentErrorMessage = "请先录制会议、导入 WAV 音频，或点击「示例会议」载入纪要。";
            return;
        }

        _agentCts?.Cancel();
        _agentCts?.Dispose();
        _agentCts = new CancellationTokenSource();

        IsAgentRunning = true;
        AgentErrorMessage = null;
        ClearPendingProposal();
        StatusMessage = "正在从会议记录提取可执行待办…";

        try
        {
            var agent = _agentRunnerFactory.Create(_currentSettings);
            var delegatingLeader = IsEnterpriseLeader ? ActiveTeamMember : null;
            var result = await agent
                .PlanMeetingTranscriptAsync(MeetingTranscript, _agentCts.Token, delegatingLeader: delegatingLeader)
                .ConfigureAwait(true);

            if (_agentCts.IsCancellationRequested)
            {
                StatusMessage = "已取消生成";
                return;
            }

            PopulateTrace(result.Trace);

            if (!result.Succeeded || result.Plan is null)
            {
                AgentErrorMessage = result.ErrorMessage ?? "未能从会议记录提取有效待办。";
                StatusMessage = "本次未修改任何任务";
                return;
            }

            _checklistTarget = null;
            _checklistSource = null;
            IsChecklistPlan = false;
            _pendingPlan = result.Plan;
            CurrentPlanSummary = result.Plan.Summary;
            ProposedActions.Clear();
            var assignees = IsEnterpriseLeader ? AssigneePickerOptions.ToList() : null;
            foreach (var action in result.Plan.Actions)
            {
                ProposedActions.Add(new ProposedActionItemViewModel(action, RecalculateProposalSelection, false, assignees));
            }

            HasPendingPlan = true;
            RecalculateProposalSelection();
            StatusMessage = $"已从会议记录提取 {result.Plan.Actions.Count} 条待办，请勾选确认后入库";
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "已取消生成";
        }
        catch (Exception ex)
        {
            _logger?.Error(ex, "Unexpected error while extracting meeting todos");
            AgentErrorMessage = $"会议待办提取异常：{ex.Message}";
            StatusMessage = "会议待办提取失败";
        }
        finally
        {
            IsAgentRunning = false;
            OnPropertyChanged(nameof(CanApplyProposal));
        }
    }

    [RelayCommand]
    private async Task SaveMeetingTranscriptAsNoteAsync()
    {
        if (string.IsNullOrWhiteSpace(MeetingTranscript))
        {
            return;
        }

        try
        {
            var localNow = _timeProvider.GetLocalNow();
            var title = $"会议纪要 · {localNow:MM-dd HH:mm}";
            var notes = MeetingTranscript;

            var item = TodoItem.Create(
                title: title,
                now: _timeProvider.GetUtcNow(),
                notes: notes,
                priority: TodoPriority.Medium,
                dueDate: DomainRules.GetLocalToday(_timeProvider),
                tags: ["meeting"]);

            await _repository.AddAsync(item).ConfigureAwait(true);
            ResetPersonalNoteFilter();
            SelectedView = TodoViewFilter.Inbox;
            await RefreshTasksAsync(preserveSelectionId: item.Id).ConfigureAwait(true);
            StatusMessage = $"已保存会议纪要便签「{item.Title}」";
        }
        catch (DomainException ex)
        {
            AgentErrorMessage = ex.Message;
        }
    }

    private async Task<bool> TranscribeAndPlanAudioAsync(string wavFilePath)
    {
        _agentCts?.Cancel();
        _agentCts?.Dispose();
        _agentCts = new CancellationTokenSource();

        AssistantSection = "Meeting";
        if (MeetingTranscript == DemoSpeechToTextService.SampleMeetingTranscript)
        {
            MeetingTranscript = string.Empty;
        }
        IsTranscribing = true;
        AgentErrorMessage = null;
        StatusMessage = $"正在语音转文字（{SpeechEngineBadgeText}）…";

        try
        {
            var token = _agentCts.Token;
            if (!await Task.Run(() => WindowsMeetingAudioRecorder.HasAudioSignal(wavFilePath, token), token).ConfigureAwait(true))
            {
                AgentErrorMessage = "这段录音是静音，未生成待办。请检查声音来源。";
                StatusMessage = "未检测到音频信号";
                return false;
            }

            var speechService = _speechServiceFactory is not null
                ? _speechServiceFactory.Create(_currentSettings)
                : new DemoSpeechToTextService();

            var result = await speechService
                .TranscribeAsync(wavFilePath, _currentSettings.Speech.LanguageHint, _agentCts.Token)
                .ConfigureAwait(true);

            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(result.Transcript))
            {
                AgentErrorMessage = "未识别到清晰人声（可能是静音或设备未开启播放）。";
                StatusMessage = "语音转写结果为空";
                return false;
            }

            MeetingTranscript = result.Transcript;
            StatusMessage = $"语音转写完成（{result.EngineName} · {result.TranscriptionDurationMs} ms），正在提取待办…";
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "已取消语音转写";
            return false;
        }
        catch (Exception ex)
        {
            AgentErrorMessage = $"语音转写失败：{ex.Message}";
            StatusMessage = "语音转写失败";
            _logger?.Warning(ex, "Speech transcription failed for {Path}", wavFilePath);
            return false;
        }
        finally
        {
            IsTranscribing = false;
        }

        await ExtractTodosFromMeetingAsync().ConfigureAwait(true);
        return true;
    }

    private void StartRecordingTimer()
    {
        StopRecordingTimer();
        var cts = new CancellationTokenSource();
        _recordingTimerCts = cts;
        _ = RunRecordingTimerAsync(cts);
    }

    private async Task RunRecordingTimerAsync(CancellationTokenSource cts)
    {
        try
        {
            while (!cts.IsCancellationRequested && IsMeetingRecording)
            {
                var elapsed = _timeProvider.GetUtcNow() - _recordingStartedUtc;
                if (elapsed < TimeSpan.Zero)
                {
                    elapsed = TimeSpan.Zero;
                }

                RecordingDurationDisplay = string.Format(
                    CultureInfo.InvariantCulture,
                    "{0:00}:{1:00}",
                    (int)elapsed.TotalMinutes,
                    elapsed.Seconds);
                await Task.Delay(TimeSpan.FromSeconds(1), cts.Token).ConfigureAwait(true);
            }
        }
        catch (OperationCanceledException)
        {
            // Stopped cleanly.
        }
    }

    private void StopRecordingTimer()
    {
        _recordingTimerCts?.Cancel();
        _recordingTimerCts?.Dispose();
        _recordingTimerCts = null;
    }

    private async Task RunPlanAsync(TodoItem? note, string? source)
    {
        if (!CanStartAssistantAction)
        {
            return;
        }

        AssistantSection = "Notes";
        if (note is null && string.IsNullOrWhiteSpace(AgentPrompt))
        {
            AgentErrorMessage = "请输入需求，或选择下方的快捷操作。";
            return;
        }

        _agentCts?.Cancel();
        _agentCts?.Dispose();
        _agentCts = new CancellationTokenSource();

        IsAgentRunning = true;
        AgentErrorMessage = null;
        ClearPendingProposal();
        var snapshot = EditNotes;
        StatusMessage = note is null ? "正在分析待办…" : "正在从便签提取待办…";

        try
        {
            var agent = _agentRunnerFactory.Create(_currentSettings);
            var result = note is null
                ? await agent.PlanAsync(AgentPrompt, _agentCts.Token).ConfigureAwait(true)
                : await agent.PlanNoteAsync(note, source ?? string.Empty, _agentCts.Token).ConfigureAwait(true);

            if (_agentCts.IsCancellationRequested)
            {
                StatusMessage = "已取消生成";
                return;
            }

            PopulateTrace(result.Trace);

            if (!result.Succeeded || result.Plan is null)
            {
                AgentErrorMessage = result.ErrorMessage ?? "生成提案失败。";
                StatusMessage = "本次未修改任何任务";
                _logger?.Warning("Agent planning failed: {Error}", AgentErrorMessage);
                return;
            }

            _checklistTarget = note?.Id;
            _checklistSource = note is null ? null : snapshot;
            IsChecklistPlan = note is not null;
            _pendingPlan = result.Plan;
            CurrentPlanSummary = result.Plan.Summary;
            ProposedActions.Clear();
            foreach (var action in result.Plan.Actions)
            {
                ProposedActions.Add(new ProposedActionItemViewModel(action, RecalculateProposalSelection, IsChecklistPlan));
            }

            HasPendingPlan = true;
            RecalculateProposalSelection();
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
    private async Task ToggleEnterpriseModeAsync()
    {
        var nextEnabled = !IsEnterpriseModeEnabled;
        IsEnterpriseModeEnabled = nextEnabled;
        if (nextEnabled)
        {
            await RefreshTeamRosterAsync(_currentSettings.Team.ActiveMemberId).ConfigureAwait(true);
        }
        else
        {
            _syncClient?.Disconnect();
            _syncHost?.Stop();
            UpdateSyncStatusIndicators();
            _agentCts?.Cancel();
            ClearPendingProposal();
            IsLeaderUnlocked = false;
            SelectedMemberFilter = null;
            ActiveTeamMember = null;
        }

        await ApplySettingsAsync(_currentSettings with
        {
            Team = _currentSettings.Team with
            {
                IsEnterpriseModeEnabled = nextEnabled,
                ActiveMemberId = nextEnabled ? ActiveTeamMember?.Id : _currentSettings.Team.ActiveMemberId,
            },
        }).ConfigureAwait(true);

        await RefreshTasksAsync().ConfigureAwait(true);
        StatusMessage = nextEnabled
            ? ActiveTeamMember is null
                ? "已开启企业协作：请点击左侧「身份与联机设置」填写姓名并验证领导或加入团队"
                : $"已开启企业协作（{ActivePersonaBadge}）"
            : "已切换回安静个人模式";
    }

    [RelayCommand]
    private Task RunSampleTeamDelegationAsync()
    {
        if (!CanStartAssistantAction) return Task.CompletedTask;
        IsAgentSelected = true;
        DelegationGoalPrompt = SamplePromptTeamDelegation;
        return RunTeamDelegationAsync();
    }

    [RelayCommand]
    private async Task RunTeamDelegationAsync()
    {
        if (!CanStartAssistantAction)
        {
            return;
        }

        IsAgentSelected = true;
        if (!IsEnterpriseLeader || ActiveTeamMember is null)
        {
            AgentErrorMessage = "请先开启「企业协作」并切换到「领导」身份后再进行团队任务拆分下发。";
            return;
        }

        AssistantSection = "Team";
        if (string.IsNullOrWhiteSpace(DelegationGoalPrompt))
        {
            AgentErrorMessage = "请输入团队目标，或试试下方的项目发布分工。";
            return;
        }

        _agentCts?.Cancel();
        _agentCts?.Dispose();
        _agentCts = new CancellationTokenSource();

        IsAgentRunning = true;
        AgentErrorMessage = null;
        ClearPendingProposal();
        StatusMessage = "AI 正在读取全员技能与当前任务负载，生成拆分与派发提案…";

        try
        {
            var agent = _agentRunnerFactory.Create(_currentSettings);
            var result = await agent
                .PlanTeamDelegationAsync(DelegationGoalPrompt, ActiveTeamMember, _agentCts.Token)
                .ConfigureAwait(true);

            if (_agentCts.IsCancellationRequested)
            {
                StatusMessage = "已取消生成";
                return;
            }

            PopulateTrace(result.Trace);

            if (!result.Succeeded || result.Plan is null)
            {
                AgentErrorMessage = result.ErrorMessage ?? "团队任务拆分失败。";
                StatusMessage = "本次未下发任何任务";
                return;
            }

            _checklistTarget = null;
            _checklistSource = null;
            IsChecklistPlan = false;
            _pendingPlan = result.Plan;
            CurrentPlanSummary = result.Plan.Summary;
            ProposedActions.Clear();
            var assignees = AssigneePickerOptions.ToList();
            foreach (var action in result.Plan.Actions)
            {
                ProposedActions.Add(new ProposedActionItemViewModel(action, RecalculateProposalSelection, false, assignees));
            }

            HasPendingPlan = true;
            RecalculateProposalSelection();
            StatusMessage = $"已生成 {result.Plan.Actions.Count} 条待下发任务，可在卡片内微调指派人后确认下发";
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "已取消生成";
        }
        catch (Exception ex)
        {
            _logger?.Error(ex, "Unexpected error during team delegation");
            AgentErrorMessage = $"团队拆分异常：{ex.Message}";
            StatusMessage = "团队拆分执行出错";
        }
        finally
        {
            IsAgentRunning = false;
            OnPropertyChanged(nameof(CanApplyProposal));
        }
    }

    public async Task RefreshTeamRosterAsync(Guid? preferredActiveMemberId = null, CancellationToken cancellationToken = default)
    {
        var members = await _repository.ListTeamMembersAsync(activeOnly: true, cancellationToken).ConfigureAwait(true);

        _suppressTeamSelectionEvents = true;
        try
        {
            TeamMembers.Clear();
            MemberFilterOptions.Clear();
            AssigneePickerOptions.Clear();

            MemberFilterOptions.Add(new AssigneeOptionViewModel(null, "全部成员"));
            AssigneePickerOptions.Add(new AssigneeOptionViewModel(null, "未指派"));

            foreach (var member in members)
            {
                TeamMembers.Add(member);
                MemberFilterOptions.Add(new AssigneeOptionViewModel(member.Id, member.Name, member.Role));
                AssigneePickerOptions.Add(new AssigneeOptionViewModel(member.Id, member.Name, member.Role));
            }

            var targetId = preferredActiveMemberId ?? ActiveTeamMember?.Id ?? _currentSettings.Team.ActiveMemberId;
            var active = targetId is { } id
                ? TeamMembers.FirstOrDefault(m => m.Id == id)
                : null;

            ActiveTeamMember = active;
            if (active is null || !active.IsLeader)
            {
                IsLeaderUnlocked = false;
            }

            var currentFilterId = SelectedMemberFilter?.MemberId;
            SelectedMemberFilter = MemberFilterOptions.FirstOrDefault(f => f.MemberId == currentFilterId)
                ?? MemberFilterOptions.FirstOrDefault();

            if (SelectedTask is not null)
            {
                EditSelectedAssignee = AssigneePickerOptions.FirstOrDefault(a => a.MemberId == SelectedTask.AssigneeId)
                    ?? AssigneePickerOptions.FirstOrDefault();
            }
        }
        finally
        {
            _suppressTeamSelectionEvents = false;
        }

        UpdateSyncStatusIndicators();
    }

    public TeamSyncDialogViewModel? CreateTeamSyncDialogViewModel()
    {
        if (_syncHost is null || _syncClient is null)
        {
            return null;
        }

        return new TeamSyncDialogViewModel(
            _repository,
            _syncHost,
            _syncClient,
            _currentSettings,
            IsLeaderUnlocked,
            _timeProvider,
            async updatedSettings =>
            {
                await ApplySettingsAsync(updatedSettings).ConfigureAwait(true);
            },
            async (leaderUnlocked, activeMemberId) =>
            {
                IsLeaderUnlocked = leaderUnlocked;
                if (!IsEnterpriseModeEnabled && (leaderUnlocked || _syncHost.IsRunning || _syncClient.IsConnected || activeMemberId is not null))
                {
                    IsEnterpriseModeEnabled = true;
                }

                await RefreshTeamRosterAsync(activeMemberId).ConfigureAwait(true);
                await RefreshTasksAsync().ConfigureAwait(true);
            });
    }

    private Guid? GetEffectiveAssigneeFilterId()
    {
        if (!IsEnterpriseModeEnabled)
        {
            return null;
        }

        if (IsEnterpriseSubordinate)
        {
            return ActiveTeamMember?.Id;
        }

        return SelectedMemberFilter?.MemberId;
    }

    private async Task NotifySyncAfterLocalMutationAsync(TodoItem item)
    {
        if (!IsEnterpriseModeEnabled) return;
        if (_syncHost is { IsRunning: true })
        {
            _syncHost.NotifyLocalDataChanged();
        }

        if (IsEnterpriseSubordinate && _syncClient is { IsConnected: true }
            && item.AssigneeId is { } assignee && assignee == _syncClient.ConnectedMemberId)
        {
            try
            {
                await _syncClient.PushTaskUpdateAsync(item).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                _logger?.Warning(ex, "Failed to push task update to LAN host");
                StatusMessage = $"已本地保存，但同步到领导主机失败：{ex.Message}";
            }
        }
    }

    private void UpdateSyncStatusIndicators()
    {
        if (_syncHost is { IsRunning: true })
        {
            IsSyncActive = true;
            SyncStatusBadge = $"主机在线 :{_syncHost.BoundPort}";
        }
        else if (_syncClient is { IsConnected: true })
        {
            IsSyncActive = true;
            SyncStatusBadge = "已连领导主机";
        }
        else
        {
            IsSyncActive = false;
            SyncStatusBadge = "身份与联机设置";
        }
    }

    private void OnRemoteTaskUpdated(object? sender, RemoteTaskUpdatedEventArgs e)
    {
        _uiDispatcher(() =>
        {
            if (!IsEnterpriseModeEnabled) return;
            _ = RefreshTasksAsync();
            StatusMessage = $"📡 {e.ActorName} 更新了「{e.TaskTitle}」（{e.Status}）";
        });
    }

    private void OnRemoteMemberJoined(object? sender, RemoteMemberJoinedEventArgs e)
    {
        _uiDispatcher(() =>
        {
            if (!IsEnterpriseModeEnabled) return;
            _ = RefreshTeamRosterAsync();
            StatusMessage = $"👋 新下属成员「{e.MemberName}」已通过局域网加入团队";
        });
    }

    private void OnRemoteSnapshotApplied(object? sender, SyncAppliedEventArgs e)
    {
        _uiDispatcher(() =>
        {
            if (!IsEnterpriseModeEnabled) return;
            _ = HandleRemoteSnapshotOnUiAsync(e);
        });
    }

    private async Task HandleRemoteSnapshotOnUiAsync(SyncAppliedEventArgs e)
    {
        await RefreshTeamRosterAsync(_syncClient?.ConnectedMemberId).ConfigureAwait(true);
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

    partial void OnSelectedMemberFilterChanged(AssigneeOptionViewModel? value)
    {
        if (_suppressTeamSelectionEvents)
        {
            return;
        }

        _ = RefreshTasksAsync();
    }

    [RelayCommand]
    private async Task ApplySelectedProposalsAsync()
    {
        if (_pendingPlan is null)
        {
            return;
        }

        if (IsChecklistPlan && (SelectedTask?.Id != _checklistTarget || EditNotes != _checklistSource))
        {
            AgentErrorMessage = "便签或正文已变化，请返回原便签，或放弃后重新提取。";
            return;
        }

        var selectedItems = ProposedActions.Where(p => p.IsSelected).ToList();
        if (selectedItems.Count == 0)
        {
            AgentErrorMessage = "请至少勾选 1 项变更再应用。";
            return;
        }

        var effectiveActions = selectedItems
            .Select(item =>
            {
                var action = item.BuildEffectiveAction();
                if (IsEnterpriseLeader && action.AssigneeId is not null && action.AssignedById is null)
                {
                    action = action with
                    {
                        AssignedById = ActiveTeamMember?.Id,
                        AssignedByNameSnapshot = ActiveTeamMember?.Name,
                    };
                }

                return action;
            })
            .ToList();

        var effectivePlan = _pendingPlan with { Actions = effectiveActions };
        var selectedIds = effectiveActions.Select(a => a.ActionId).ToHashSet();

        AgentErrorMessage = null;
        try
        {
            var result = await _repository
                .ApplyPlanAsync(effectivePlan, selectedIds, _timeProvider.GetUtcNow())
                .ConfigureAwait(true);

            if (IsEnterpriseModeEnabled) _syncHost?.NotifyLocalDataChanged();

            if (!result.UndoBatch.IsEmpty)
            {
                _undoService.Push(result.UndoBatch);
            }

            var keepDraft = IsChecklistPlan;
            var delegatedCount = effectiveActions.Count(a => a.AssigneeId is not null);
            ClearPendingProposal();
            await ReloadTasksAsync(null, keepDraft, CancellationToken.None).ConfigureAwait(true);

            var msg = keepDraft
                ? $"已添加 {result.AppliedCount} 条待办"
                : delegatedCount > 0
                    ? $"已下发 {result.AppliedCount} 项团队任务"
                    : $"已应用 AI 提案（{result.AppliedCount} 项变更）";
            ShowUndoToast(msg);
            StatusMessage = _syncHost is { IsRunning: true } && delegatedCount > 0
                ? $"{msg} · 已实时推送至在线下属端（可按 Ctrl+Z 撤回）"
                : $"{msg} · 可按 Ctrl+Z 一键整批撤回";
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

    public void Dispose()
    {
        _undoService.StateChanged -= OnUndoStateChanged;
        if (_syncHost is not null)
        {
            _syncHost.RemoteTaskUpdated -= OnRemoteTaskUpdated;
            _syncHost.RemoteMemberJoined -= OnRemoteMemberJoined;
        }

        if (_syncClient is not null)
        {
            _syncClient.SnapshotApplied -= OnRemoteSnapshotApplied;
        }

        StopRecordingTimer();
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

    partial void OnSelectedTaskChanging(TodoItemRowViewModel? value)
    {
        if (HasUnsavedText && SelectedTask is { } previous)
        {
            _noteDrafts[previous.Id] = new(previous.Title, previous.Notes, EditTitle, EditNotes);
        }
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
        // Never overlay a stale draft on text changed by another operation.
        _noteDrafts.Remove(item.Id, out var draft);
        EditTitle = draft?.OriginalTitle == item.Title ? draft.Title : item.Title;
        EditNotes = draft?.OriginalNotes == item.Notes ? draft.Notes : item.Notes;
        EditStatusIndex = (int)item.Status;
        EditPriorityIndex = (int)item.Priority;
        EditDueDateText = item.DueDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? string.Empty;
        EditTagsText = string.Join(", ", item.Tags);
        EditSelectedAssignee = AssigneePickerOptions.FirstOrDefault(a => a.MemberId == item.AssigneeId)
            ?? AssigneePickerOptions.FirstOrDefault();

        foreach (var sub in item.SubTasks)
        {
            EditSubTasks.Add(new SubTaskItemViewModel(sub.Id, sub.Title, sub.IsCompleted));
        }
    }

    partial void OnHasPendingPlanChanged(bool value)
    {
        OnPropertyChanged(nameof(CanApplyProposal));
        OnPropertyChanged(nameof(ApplyProposalButtonText));
    }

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
        SpeechEngineBadgeText = _speechServiceFactory?.FormatEngineBadge(settings) ?? "未配置转写";
        MeetingCaptureSourceIndex = (int)settings.Speech.CaptureSource;
        IsEnterpriseModeEnabled = settings.Team.IsEnterpriseModeEnabled;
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
        IsChecklistPlan = false;
        _checklistSource = null;
        _checklistTarget = null;
        AgentErrorMessage = null;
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
