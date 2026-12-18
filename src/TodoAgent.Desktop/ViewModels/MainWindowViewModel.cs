using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Serilog;
using TodoAgent.Desktop.Messages;
using TodoAgent.Desktop.Services;
using TodoAgent.Domain.Abstractions;
using TodoAgent.Domain.Speech;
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

    public void Dispose()
    {
        _messenger.UnregisterAll(this);
        _undoService.StateChanged -= OnUndoStateChanged;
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

    private void OnSearchTextAutoRefreshRequested(object? sender, EventArgs e) =>
        _messenger.Send(new TasksRefreshRequestedMessage());

    private void OnTeamMemberFilterChanged(object? sender, EventArgs e) =>
        _messenger.Send(new TasksRefreshRequestedMessage());

    private void OnAssistantPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AssistantPanelViewModel.IsAgentRunning)
            or nameof(AssistantPanelViewModel.HasPendingPlan))
        {
            OnPropertyChanged(nameof(IsMeetingBusy));
            OnPropertyChanged(nameof(CanStartAssistantAction));
        }
    }

    private void OnMeetingPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MeetingRecorderViewModel.IsMeetingRecording)
            or nameof(MeetingRecorderViewModel.IsChangingRecording)
            or nameof(MeetingRecorderViewModel.IsTranscribing))
        {
            OnPropertyChanged(nameof(IsMeetingBusy));
            OnPropertyChanged(nameof(CanStartAssistantAction));
        }
    }

    private void OnTeamPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TeamCollaborationViewModel.IsLeaderUnlocked)
            && !Team.IsLeaderUnlocked
            && Assistant.IsTeamSection)
        {
            Assistant.AssistantSection = "Notes";
        }
    }
}
