using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Serilog;
using TodoAgent.Domain.Abstractions;
using TodoAgent.Domain.Models;
using TodoAgent.Domain.Team;
using TodoAgent.Infrastructure.Settings;
using TodoAgent.Infrastructure.Sync;

namespace TodoAgent.Desktop.ViewModels;

/// <summary>
/// Manages enterprise collaboration mode, team roster, role/unlock state,
/// assignee picker options, and LAN host/client synchronization events.
/// </summary>
public sealed partial class TeamCollaborationViewModel : ObservableObject, IDisposable
{
    private readonly ITodoRepository _repository;
    private readonly LanTeamSyncHost? _syncHost;
    private readonly LanTeamSyncClient? _syncClient;
    private readonly Action<Action> _uiDispatcher;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger? _logger;
    private bool _suppressSelectionEvents;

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
    private string _delegationGoalPrompt = string.Empty;

    [ObservableProperty]
    private string _syncStatusBadge = "单机模式";

    [ObservableProperty]
    private bool _isSyncActive;

    public TeamCollaborationViewModel(
        ITodoRepository repository,
        LanTeamSyncHost? syncHost,
        LanTeamSyncClient? syncClient,
        Action<Action> uiDispatcher,
        TimeProvider timeProvider,
        ILogger? logger = null)
    {
        _repository = repository;
        _syncHost = syncHost;
        _syncClient = syncClient;
        _uiDispatcher = uiDispatcher;
        _timeProvider = timeProvider;
        _logger = logger;

        if (_syncHost is not null)
        {
            _syncHost.RemoteTaskUpdated += OnRemoteTaskUpdated;
            _syncHost.RemoteMemberJoined += OnRemoteMemberJoined;
        }

        if (_syncClient is not null)
        {
            _syncClient.SnapshotApplied += OnRemoteSnapshotApplied;
            _syncClient.SyncConflictDetected += OnSyncConflictDetected;
        }
    }

    public event EventHandler? MemberFilterChanged;

    public event EventHandler<RemoteTaskUpdatedEventArgs>? HostRemoteTaskUpdated;

    public event EventHandler<RemoteMemberJoinedEventArgs>? HostRemoteMemberJoined;

    public event EventHandler<SyncAppliedEventArgs>? ClientSnapshotApplied;

    public event EventHandler<SyncConflictEventArgs>? ClientSyncConflictDetected;

    public ObservableCollection<TeamMember> TeamMembers { get; } = [];

    public ObservableCollection<AssigneeOptionViewModel> MemberFilterOptions { get; } = [];

    public ObservableCollection<AssigneeOptionViewModel> AssigneePickerOptions { get; } = [];

    public bool IsCurrentUserLeader => !IsEnterpriseModeEnabled || IsEnterpriseLeader;

    public bool IsEnterpriseLeader => IsEnterpriseModeEnabled && IsLeaderUnlocked && ActiveTeamMember?.IsLeader == true;

    public bool IsEnterpriseSubordinate => IsEnterpriseModeEnabled && ActiveTeamMember is { IsLeader: false };

    public string EnterpriseModeToggleText => IsEnterpriseModeEnabled ? "企业协作：已开启" : "开启企业协作";

    public bool IsHostRunning => _syncHost is { IsRunning: true };

    public Guid? ConnectedClientMemberId => _syncClient?.ConnectedMemberId;

    public string ActivePersonaBadge
    {
        get
        {
            if (ActiveTeamMember is null)
            {
                return "未设置身份";
            }

            if (ActiveTeamMember.IsLeader)
            {
                return IsLeaderUnlocked
                    ? $"👑 {ActiveTeamMember.Name}（领导）"
                    : $"🔒 {ActiveTeamMember.Name}（领导已锁定）";
            }

            return $"👤 {ActiveTeamMember.Name}（下属）";
        }
    }

    public Guid? GetEffectiveAssigneeFilterId()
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

    public void ResetPersonalFilter()
    {
        if (SelectedMemberFilter?.MemberId is not null)
        {
            SelectedMemberFilter = MemberFilterOptions.FirstOrDefault(option => option.MemberId is null);
        }
    }

    public async Task RefreshRosterAsync(
        AppSettings currentSettings,
        Guid? preferredActiveMemberId = null,
        CancellationToken cancellationToken = default)
    {
        var members = await _repository.ListTeamMembersAsync(activeOnly: true, cancellationToken).ConfigureAwait(true);

        _suppressSelectionEvents = true;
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

            var targetId = preferredActiveMemberId ?? ActiveTeamMember?.Id ?? currentSettings.Team.ActiveMemberId;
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
        }
        finally
        {
            _suppressSelectionEvents = false;
        }

        UpdateSyncStatusIndicators();
    }

    public TeamSyncDialogViewModel? CreateDialogViewModel(
        AppSettings currentSettings,
        Func<AppSettings, Task> saveSettingsAsync,
        Func<bool, Guid?, Task> onIdentityOrStateChangedAsync)
    {
        if (_syncHost is null || _syncClient is null)
        {
            return null;
        }

        return new TeamSyncDialogViewModel(
            _repository,
            _syncHost,
            _syncClient,
            currentSettings,
            IsLeaderUnlocked,
            _timeProvider,
            saveSettingsAsync,
            async (leaderUnlocked, activeMemberId) =>
            {
                IsLeaderUnlocked = leaderUnlocked;
                if (!IsEnterpriseModeEnabled && (leaderUnlocked || _syncHost.IsRunning || _syncClient.IsConnected || activeMemberId is not null))
                {
                    IsEnterpriseModeEnabled = true;
                }

                await onIdentityOrStateChangedAsync(leaderUnlocked, activeMemberId).ConfigureAwait(true);
            });
    }

    public async Task StopEndpointsAndResetPersonaAsync()
    {
        _syncClient?.Disconnect();
        if (_syncHost is not null)
        {
            await _syncHost.StopAsync().ConfigureAwait(true);
        }

        UpdateSyncStatusIndicators();
        IsLeaderUnlocked = false;
        SelectedMemberFilter = null;
        ActiveTeamMember = null;
    }

    public void NotifyHostDataChanged()
    {
        if (IsEnterpriseModeEnabled)
        {
            _syncHost?.NotifyLocalDataChanged();
        }
    }

    public async Task<string?> NotifySyncAfterLocalMutationAsync(TodoItem item)
    {
        if (!IsEnterpriseModeEnabled)
        {
            return null;
        }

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
                return $"已本地保存，但同步到领导主机失败：{ex.Message}";
            }
        }

        return null;
    }

    public void UpdateSyncStatusIndicators()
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

    public void Dispose()
    {
        if (_syncHost is not null)
        {
            _syncHost.RemoteTaskUpdated -= OnRemoteTaskUpdated;
            _syncHost.RemoteMemberJoined -= OnRemoteMemberJoined;
        }

        if (_syncClient is not null)
        {
            _syncClient.SnapshotApplied -= OnRemoteSnapshotApplied;
            _syncClient.SyncConflictDetected -= OnSyncConflictDetected;
        }
    }

    partial void OnSelectedMemberFilterChanged(AssigneeOptionViewModel? value)
    {
        if (_suppressSelectionEvents)
        {
            return;
        }

        MemberFilterChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnRemoteTaskUpdated(object? sender, RemoteTaskUpdatedEventArgs e)
    {
        _uiDispatcher(() =>
        {
            if (!IsEnterpriseModeEnabled) return;
            HostRemoteTaskUpdated?.Invoke(this, e);
        });
    }

    private void OnRemoteMemberJoined(object? sender, RemoteMemberJoinedEventArgs e)
    {
        _uiDispatcher(() =>
        {
            if (!IsEnterpriseModeEnabled) return;
            HostRemoteMemberJoined?.Invoke(this, e);
        });
    }

    private void OnRemoteSnapshotApplied(object? sender, SyncAppliedEventArgs e)
    {
        _uiDispatcher(() =>
        {
            if (!IsEnterpriseModeEnabled) return;
            ClientSnapshotApplied?.Invoke(this, e);
        });
    }

    private void OnSyncConflictDetected(object? sender, SyncConflictEventArgs e)
    {
        _uiDispatcher(() =>
        {
            if (!IsEnterpriseModeEnabled) return;
            ClientSyncConflictDetected?.Invoke(this, e);
        });
    }
}
