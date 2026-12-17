using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TodoAgent.Domain.Abstractions;
using TodoAgent.Domain.Team;
using TodoAgent.Domain.Validation;
using TodoAgent.Infrastructure.Settings;
using TodoAgent.Infrastructure.Sync;

namespace TodoAgent.Desktop.ViewModels;

public sealed partial class TeamSyncDialogViewModel : ObservableObject
{
    private readonly ITodoRepository _repository;
    private readonly LanTeamSyncHost _syncHost;
    private readonly LanTeamSyncClient _syncClient;
    private readonly TimeProvider _timeProvider;
    private readonly Func<AppSettings, Task> _saveTeamSettingsAsync;
    private readonly Func<bool, Guid?, Task> _onIdentityOrStateChangedAsync;

    private AppSettings _settings;

    // Leader onboarding / verification
    [ObservableProperty]
    private string _leaderSetupName = string.Empty;

    [ObservableProperty]
    private string _leaderSetupSkills = string.Empty;

    [ObservableProperty]
    private string _leaderSetupPasscode = string.Empty;

    [ObservableProperty]
    private string _unlockPasscodeInput = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasConfiguredLeader))]
    [NotifyPropertyChangedFor(nameof(NeedsLeaderUnlock))]
    [NotifyPropertyChangedFor(nameof(CanManageTeam))]
    [NotifyPropertyChangedFor(nameof(IdentityStatusText))]
    private bool _isLeaderUnlocked;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasConfiguredLeader))]
    [NotifyPropertyChangedFor(nameof(NeedsLeaderUnlock))]
    [NotifyPropertyChangedFor(nameof(IdentityStatusText))]
    private string _configuredLeaderName = string.Empty;

    // Subordinate self-registration & LAN join
    [ObservableProperty]
    private string _joinMemberName = string.Empty;

    [ObservableProperty]
    private string _joinMemberSkills = string.Empty;

    [ObservableProperty]
    private string _remoteHostUrl;

    [ObservableProperty]
    private string _remotePairingCode;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ClientStatusText))]
    [NotifyPropertyChangedFor(nameof(IdentityStatusText))]
    private bool _isClientConnected;

    // Leader-only member roster editor
    [ObservableProperty]
    private string _newMemberName = string.Empty;

    [ObservableProperty]
    private string _newMemberSkills = string.Empty;

    [ObservableProperty]
    private string? _teamErrorMessage;

    // Leader-only LAN Host controls
    [ObservableProperty]
    private int _hostPort;

    [ObservableProperty]
    private string _hostPairingCode;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HostStatusText))]
    [NotifyPropertyChangedFor(nameof(HostToggleButtonText))]
    private bool _isHostRunning;

    [ObservableProperty]
    private string _hostAddressesText = string.Empty;

    [ObservableProperty]
    private string? _syncFeedbackMessage;

    [ObservableProperty]
    private bool _isSyncBusy;

    public TeamSyncDialogViewModel(
        ITodoRepository repository,
        LanTeamSyncHost syncHost,
        LanTeamSyncClient syncClient,
        AppSettings currentSettings,
        bool isLeaderUnlocked,
        TimeProvider timeProvider,
        Func<AppSettings, Task> saveTeamSettingsAsync,
        Func<bool, Guid?, Task> onIdentityOrStateChangedAsync)
    {
        _repository = repository;
        _syncHost = syncHost;
        _syncClient = syncClient;
        _settings = currentSettings;
        _isLeaderUnlocked = isLeaderUnlocked;
        _timeProvider = timeProvider;
        _saveTeamSettingsAsync = saveTeamSettingsAsync;
        _onIdentityOrStateChangedAsync = onIdentityOrStateChangedAsync;

        _hostPort = currentSettings.Team.SyncPort;
        _hostPairingCode = string.IsNullOrWhiteSpace(currentSettings.Team.HostPairingCode)
            ? LanNetworkHelper.GeneratePairingCode()
            : currentSettings.Team.HostPairingCode;

        _remoteHostUrl = currentSettings.Team.RemoteHostUrl;
        _remotePairingCode = currentSettings.Team.RemotePairingCode;

        SyncHostAndClientState();
    }

    public ObservableCollection<TeamMemberWorkloadRowViewModel> Members { get; } = [];

    public bool HasConfiguredLeader =>
        !string.IsNullOrWhiteSpace(_settings.Team.LeaderPasscodeHash)
        && _settings.Team.WorkspaceRole == WorkspaceTeamRole.Leader;

    public bool NeedsLeaderUnlock => HasConfiguredLeader && !IsLeaderUnlocked;

    public bool CanManageTeam => HasConfiguredLeader && IsLeaderUnlocked;

    public string IdentityStatusText
    {
        get
        {
            if (IsClientConnected)
            {
                return $"当前身份：👤 {_syncClient.ConnectedMemberName}（已实名接入领导主机）";
            }

            if (CanManageTeam)
            {
                return $"当前身份：👑 {ConfiguredLeaderName}（已通过口令验证的领导）";
            }

            if (NeedsLeaderUnlock)
            {
                return $"当前身份：🔒 {ConfiguredLeaderName}（领导权限已锁定，请输入口令解锁）";
            }

            return "尚未设置企业身份：请在下方填写自己的姓名，选择「我是领导」创建团队，或选择「我是下属」加入团队。";
        }
    }

    public string HostStatusText => IsHostRunning
        ? $"● 领导主机运行中（端口 {_syncHost.BoundPort} · 配对码 {_syncHost.PairingCode}）"
        : "○ 领导主机未启动（仅已解锁的领导端可启动）";

    public string HostToggleButtonText => IsHostRunning ? "停止领导主机" : "启动领导端局域网主机";

    public string ClientStatusText => IsClientConnected
        ? $"● 已实名接入领导主机：{_syncClient.ConnectedHostUrl}（{_syncClient.ConnectedMemberName}）"
        : "○ 未连接到领导主机";

    public async Task LoadAsync()
    {
        var today = DomainRules.GetLocalToday(_timeProvider);
        var workloads = await _repository.GetTeamWorkloadAsync(today).ConfigureAwait(true);

        Members.Clear();
        foreach (var w in workloads)
        {
            Members.Add(new TeamMemberWorkloadRowViewModel(w));
        }

        var leader = workloads.FirstOrDefault(w => w.Role == TeamRole.Leader);
        ConfiguredLeaderName = leader?.MemberName ?? "领导";
        OnPropertyChanged(nameof(HasConfiguredLeader));
        OnPropertyChanged(nameof(NeedsLeaderUnlock));
        OnPropertyChanged(nameof(CanManageTeam));
        OnPropertyChanged(nameof(IdentityStatusText));
    }

    [RelayCommand]
    private async Task CreateLeaderIdentityAsync()
    {
        TeamErrorMessage = null;
        if (string.IsNullOrWhiteSpace(LeaderSetupName))
        {
            TeamErrorMessage = "请填写你自己的姓名。";
            return;
        }

        if (string.IsNullOrWhiteSpace(LeaderSetupPasscode)
            || LeaderSetupPasscode.Trim().Length < LeaderPasscodeHasher.MinPasscodeLength)
        {
            TeamErrorMessage = $"请设置至少 {LeaderPasscodeHasher.MinPasscodeLength} 位的领导管理口令。";
            return;
        }

        try
        {
            if (_syncClient.IsConnected)
            {
                _syncClient.Disconnect();
            }

            var skills = ParseSkills(LeaderSetupSkills);
            var existingMembers = await _repository.ListTeamMembersAsync(activeOnly: false).ConfigureAwait(true);
            var existingLeader = existingMembers.FirstOrDefault(m => m.IsLeader);

            TeamMember leader;
            if (existingLeader is not null)
            {
                existingLeader.UpdateProfile(LeaderSetupName, TeamRole.Leader, skills, isActive: true);
                leader = existingLeader;
            }
            else
            {
                leader = TeamMember.Create(LeaderSetupName, TeamRole.Leader, _timeProvider.GetUtcNow(), skills);
            }

            await _repository.UpsertTeamMemberAsync(leader).ConfigureAwait(true);

            var passcodeHash = LeaderPasscodeHasher.HashPasscode(LeaderSetupPasscode);
            LeaderSetupPasscode = string.Empty;
            IsLeaderUnlocked = true;

            _settings = _settings with
            {
                Team = _settings.Team with
                {
                    IsEnterpriseModeEnabled = true,
                    WorkspaceRole = WorkspaceTeamRole.Leader,
                    ActiveMemberId = leader.Id,
                    LeaderPasscodeHash = passcodeHash,
                },
            };

            await _saveTeamSettingsAsync(_settings).ConfigureAwait(true);
            await LoadAsync().ConfigureAwait(true);
            await _onIdentityOrStateChangedAsync(true, leader.Id).ConfigureAwait(true);

            SyncFeedbackMessage = $"已创建领导身份「{leader.Name}」（口令已加盐哈希存储）。现在你可以添加成员或启动局域网主机让下属实名加入。";
        }
        catch (Exception ex) when (ex is DomainException or ArgumentException)
        {
            TeamErrorMessage = ex.Message;
        }
    }

    [RelayCommand]
    private async Task UnlockLeaderAsync()
    {
        TeamErrorMessage = null;
        if (!LeaderPasscodeHasher.VerifyPasscode(UnlockPasscodeInput, _settings.Team.LeaderPasscodeHash))
        {
            TeamErrorMessage = "领导口令不正确，验证未通过。";
            return;
        }

        UnlockPasscodeInput = string.Empty;
        IsLeaderUnlocked = true;

        var members = await _repository.ListTeamMembersAsync(activeOnly: true).ConfigureAwait(true);
        var leader = members.FirstOrDefault(m => m.IsLeader);
        await _onIdentityOrStateChangedAsync(true, leader?.Id).ConfigureAwait(true);
        SyncFeedbackMessage = "领导口令验证通过，已解锁团队管理与任务下发权限。";
    }

    [RelayCommand]
    private async Task LockLeaderAsync()
    {
        if (_syncHost.IsRunning)
        {
            await _syncHost.StopAsync().ConfigureAwait(true);
            SyncHostAndClientState();
        }

        IsLeaderUnlocked = false;
        await _onIdentityOrStateChangedAsync(false, _settings.Team.ActiveMemberId).ConfigureAwait(true);
        SyncFeedbackMessage = "已锁定领导权限。";
    }

    [RelayCommand]
    private async Task AddSubordinateAsync()
    {
        TeamErrorMessage = null;
        if (!CanManageTeam)
        {
            TeamErrorMessage = "仅通过口令验证的领导可以管理团队成员。";
            return;
        }

        try
        {
            var skills = ParseSkills(NewMemberSkills);
            var member = TeamMember.Create(NewMemberName, TeamRole.Member, _timeProvider.GetUtcNow(), skills);
            await _repository.UpsertTeamMemberAsync(member).ConfigureAwait(true);

            NewMemberName = string.Empty;
            NewMemberSkills = string.Empty;

            if (_syncHost.IsRunning)
            {
                _syncHost.NotifyLocalDataChanged();
            }

            await LoadAsync().ConfigureAwait(true);
            await _onIdentityOrStateChangedAsync(true, _settings.Team.ActiveMemberId).ConfigureAwait(true);
        }
        catch (DomainException ex)
        {
            TeamErrorMessage = ex.Message;
        }
    }

    [RelayCommand]
    private async Task DeleteMemberAsync(TeamMemberWorkloadRowViewModel? row)
    {
        if (row is null)
        {
            return;
        }

        TeamErrorMessage = null;
        if (!CanManageTeam)
        {
            TeamErrorMessage = "仅通过口令验证的领导可以移除成员。";
            return;
        }

        if (row.IsLeader)
        {
            TeamErrorMessage = "不能删除当前领导账号。";
            return;
        }

        await _repository.DeleteTeamMemberAsync(row.MemberId).ConfigureAwait(true);

        if (_syncHost.IsRunning)
        {
            _syncHost.NotifyLocalDataChanged();
        }

        await LoadAsync().ConfigureAwait(true);
        await _onIdentityOrStateChangedAsync(true, _settings.Team.ActiveMemberId).ConfigureAwait(true);
    }

    [RelayCommand]
    private void RegeneratePairingCode()
    {
        if (IsHostRunning || !CanManageTeam)
        {
            return;
        }

        HostPairingCode = LanNetworkHelper.GeneratePairingCode();
    }

    [RelayCommand]
    private async Task ToggleHostAsync()
    {
        SyncFeedbackMessage = null;
        if (!CanManageTeam)
        {
            SyncFeedbackMessage = "请先验证领导口令并解锁领导身份，再启动局域网主机。";
            return;
        }

        try
        {
            if (_syncHost.IsRunning)
            {
                await _syncHost.StopAsync().ConfigureAwait(true);
                SyncHostAndClientState();
                SyncFeedbackMessage = "已停止领导端局域网主机。";
                await _onIdentityOrStateChangedAsync(true, _settings.Team.ActiveMemberId).ConfigureAwait(true);
                return;
            }

            if (_syncClient.IsConnected)
            {
                _syncClient.Disconnect();
            }

            if (string.IsNullOrWhiteSpace(HostPairingCode))
            {
                HostPairingCode = LanNetworkHelper.GeneratePairingCode();
            }

            var port = Math.Clamp(HostPort, 1024, 65535);
            await _syncHost.StartAsync(port, HostPairingCode).ConfigureAwait(true);
            HostPort = _syncHost.BoundPort;

            _settings = _settings with
            {
                Team = _settings.Team with
                {
                    IsEnterpriseModeEnabled = true,
                    SyncPort = HostPort,
                    HostPairingCode = HostPairingCode,
                },
            };
            await _saveTeamSettingsAsync(_settings).ConfigureAwait(true);

            SyncHostAndClientState();
            SyncFeedbackMessage = $"领导主机已启动！把主机地址和 6 位配对码（{HostPairingCode}）发给下属，下属填写自己姓名即可加入。";
            await _onIdentityOrStateChangedAsync(true, _settings.Team.ActiveMemberId).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            SyncFeedbackMessage = $"启动主机失败：{ex.Message}";
            SyncHostAndClientState();
        }
    }

    [RelayCommand]
    private async Task JoinAsSubordinateAsync()
    {
        SyncFeedbackMessage = null;
        if (string.IsNullOrWhiteSpace(JoinMemberName))
        {
            SyncFeedbackMessage = "请先填写你自己的姓名。";
            return;
        }

        if (string.IsNullOrWhiteSpace(RemoteHostUrl) || string.IsNullOrWhiteSpace(RemotePairingCode))
        {
            SyncFeedbackMessage = "请填写领导端主机地址和 6 位配对码。";
            return;
        }

        IsSyncBusy = true;
        try
        {
            if (_syncHost.IsRunning)
            {
                await _syncHost.StopAsync().ConfigureAwait(true);
            }

            var skills = ParseSkills(JoinMemberSkills);
            var deviceSecret = string.IsNullOrWhiteSpace(_settings.Team.ClientDeviceSecret)
                ? LeaderPasscodeHasher.GenerateSessionToken()
                : _settings.Team.ClientDeviceSecret;
            var (joined, initialSync) = await _syncClient
                .JoinAndStartAsync(
                    RemoteHostUrl,
                    RemotePairingCode,
                    JoinMemberName,
                    skills,
                    deviceCredential: deviceSecret,
                    expectedCertificateFingerprint: string.IsNullOrWhiteSpace(_settings.Team.RemoteCertificateFingerprint)
                        ? null
                        : _settings.Team.RemoteCertificateFingerprint)
                .ConfigureAwait(true);

            IsLeaderUnlocked = false;
            _settings = _settings with
            {
                Team = _settings.Team with
                {
                    IsEnterpriseModeEnabled = true,
                    WorkspaceRole = WorkspaceTeamRole.Member,
                    ActiveMemberId = joined.MemberId,
                    RemoteHostUrl = RemoteHostUrl.Trim(),
                    RemotePairingCode = RemotePairingCode.Trim(),
                    RemoteSessionToken = joined.SessionToken,
                    ClientDeviceSecret = deviceSecret,
                    RemoteCertificateFingerprint = _syncClient.PinnedCertificateFingerprint ?? _settings.Team.RemoteCertificateFingerprint,
                },
            };
            await _saveTeamSettingsAsync(_settings).ConfigureAwait(true);

            SyncHostAndClientState();
            await LoadAsync().ConfigureAwait(true);
            await _onIdentityOrStateChangedAsync(false, joined.MemberId).ConfigureAwait(true);

            SyncFeedbackMessage = $"已以「{joined.MemberName}（下属）」身份加入「{joined.LeaderName}」的团队并获取专属会话凭证（已同步 {initialSync.AddedCount} 条任务）。";
        }
        catch (Exception ex)
        {
            SyncFeedbackMessage = $"加入团队失败：{ex.Message}";
            SyncHostAndClientState();
        }
        finally
        {
            IsSyncBusy = false;
        }
    }

    [RelayCommand]
    private async Task DisconnectClientAsync()
    {
        _syncClient.Disconnect();
        SyncHostAndClientState();
        SyncFeedbackMessage = "已断开与领导主机的实时连接。";
        await _onIdentityOrStateChangedAsync(false, _settings.Team.ActiveMemberId).ConfigureAwait(true);
    }

    private void SyncHostAndClientState()
    {
        IsHostRunning = _syncHost.IsRunning;
        IsClientConnected = _syncClient.IsConnected;
        HostAddressesText = IsHostRunning
            ? string.Join("   |   ", _syncHost.AccessibleUrls)
            : string.Empty;
    }

    private static string[] ParseSkills(string text) =>
        (text ?? string.Empty).Split([',', '，', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
