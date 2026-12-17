using System.Collections.ObjectModel;
using System.Diagnostics;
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
    private readonly Func<Guid?, Task> _onRosterOrConnectionChangedAsync;

    private AppSettings _settings;

    [ObservableProperty]
    private string _newMemberName = string.Empty;

    [ObservableProperty]
    private int _newMemberRoleIndex = 1; // 0 = Leader, 1 = Member

    [ObservableProperty]
    private string _newMemberSkills = string.Empty;

    [ObservableProperty]
    private string? _teamErrorMessage;

    // LAN Host controls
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

    // LAN Client controls
    [ObservableProperty]
    private string _remoteHostUrl;

    [ObservableProperty]
    private string _remotePairingCode;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ClientStatusText))]
    [NotifyPropertyChangedFor(nameof(CanConnectAsMember))]
    private bool _isClientConnected;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanConnectAsMember))]
    private AssigneeOptionViewModel? _selectedRemoteMember;

    [ObservableProperty]
    private string? _syncFeedbackMessage;

    [ObservableProperty]
    private bool _isSyncBusy;

    public TeamSyncDialogViewModel(
        ITodoRepository repository,
        LanTeamSyncHost syncHost,
        LanTeamSyncClient syncClient,
        AppSettings currentSettings,
        TimeProvider timeProvider,
        Func<AppSettings, Task> saveTeamSettingsAsync,
        Func<Guid?, Task> onRosterOrConnectionChangedAsync)
    {
        _repository = repository;
        _syncHost = syncHost;
        _syncClient = syncClient;
        _settings = currentSettings;
        _timeProvider = timeProvider;
        _saveTeamSettingsAsync = saveTeamSettingsAsync;
        _onRosterOrConnectionChangedAsync = onRosterOrConnectionChangedAsync;

        _hostPort = currentSettings.Team.SyncPort;
        _hostPairingCode = string.IsNullOrWhiteSpace(currentSettings.Team.HostPairingCode)
            ? LanNetworkHelper.GeneratePairingCode()
            : currentSettings.Team.HostPairingCode;

        _remoteHostUrl = currentSettings.Team.RemoteHostUrl;
        _remotePairingCode = currentSettings.Team.RemotePairingCode;

        SyncHostAndClientState();
    }

    public ObservableCollection<TeamMemberWorkloadRowViewModel> Members { get; } = [];

    public ObservableCollection<AssigneeOptionViewModel> RemoteMembers { get; } = [];

    public string HostStatusText => IsHostRunning
        ? $"● 领导主机运行中（端口 {_syncHost.BoundPort} · 配对码 {_syncHost.PairingCode}）"
        : "○ 领导主机未启动（启动后局域网或本机双开窗口可实时接收派发）";

    public string HostToggleButtonText => IsHostRunning ? "停止领导主机" : "启动领导端局域网主机";

    public string ClientStatusText => IsClientConnected
        ? $"● 已连接领导主机：{_syncClient.ConnectedHostUrl}"
        : "○ 未连接到领导主机";

    public bool CanConnectAsMember => !IsClientConnected && SelectedRemoteMember?.MemberId is not null && !IsSyncBusy;

    public async Task LoadMembersAsync()
    {
        var today = DomainRules.GetLocalToday(_timeProvider);
        var workloads = await _repository.GetTeamWorkloadAsync(today).ConfigureAwait(true);

        Members.Clear();
        foreach (var w in workloads)
        {
            Members.Add(new TeamMemberWorkloadRowViewModel(w));
        }
    }

    [RelayCommand]
    private async Task AddMemberAsync()
    {
        TeamErrorMessage = null;
        try
        {
            var role = NewMemberRoleIndex == 0 ? TeamRole.Leader : TeamRole.Member;
            var skills = NewMemberSkills
                .Split([',', '，', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            var member = TeamMember.Create(NewMemberName, role, _timeProvider.GetUtcNow(), skills);
            await _repository.UpsertTeamMemberAsync(member).ConfigureAwait(true);

            NewMemberName = string.Empty;
            NewMemberSkills = string.Empty;

            if (_syncHost.IsRunning)
            {
                _syncHost.NotifyLocalDataChanged();
            }

            await LoadMembersAsync().ConfigureAwait(true);
            await _onRosterOrConnectionChangedAsync(null).ConfigureAwait(true);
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
        await _repository.DeleteTeamMemberAsync(row.MemberId).ConfigureAwait(true);

        if (_syncHost.IsRunning)
        {
            _syncHost.NotifyLocalDataChanged();
        }

        await LoadMembersAsync().ConfigureAwait(true);
        await _onRosterOrConnectionChangedAsync(null).ConfigureAwait(true);
    }

    [RelayCommand]
    private void RegeneratePairingCode()
    {
        if (IsHostRunning)
        {
            return;
        }

        HostPairingCode = LanNetworkHelper.GeneratePairingCode();
    }

    [RelayCommand]
    private async Task ToggleHostAsync()
    {
        SyncFeedbackMessage = null;
        try
        {
            if (_syncHost.IsRunning)
            {
                _syncHost.Stop();
                SyncHostAndClientState();
                SyncFeedbackMessage = "已停止领导端局域网主机。";
                await _onRosterOrConnectionChangedAsync(null).ConfigureAwait(true);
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
            _syncHost.Start(port, HostPairingCode);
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
            SyncFeedbackMessage = $"主机已启动！本机双开地址 http://127.0.0.1:{HostPort}，配对码 {HostPairingCode}。";
            await _onRosterOrConnectionChangedAsync(null).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            SyncFeedbackMessage = $"启动主机失败：{ex.Message}";
            SyncHostAndClientState();
        }
    }

    [RelayCommand]
    private void LaunchSubordinateDemoWindow()
    {
        try
        {
            var exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath))
            {
                SyncFeedbackMessage = "无法定位当前程序路径。";
                return;
            }

            var startInfo = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = "--profile=member-demo",
                UseShellExecute = true,
            };
            Process.Start(startInfo);
            SyncFeedbackMessage = "已启动独立「下属演示窗口」（隔离数据目录），请在右侧新窗口点击「企业协作 → 局域网联机」填入本机地址与配对码接入！";
        }
        catch (Exception ex)
        {
            SyncFeedbackMessage = $"启动演示窗口失败：{ex.Message}";
        }
    }

    [RelayCommand]
    private async Task FetchRemoteTeamAsync()
    {
        SyncFeedbackMessage = null;
        if (string.IsNullOrWhiteSpace(RemoteHostUrl) || string.IsNullOrWhiteSpace(RemotePairingCode))
        {
            SyncFeedbackMessage = "请输入领导端主机地址和 6 位配对码。";
            return;
        }

        IsSyncBusy = true;
        try
        {
            var info = await _syncClient.FetchHealthAsync(RemoteHostUrl, RemotePairingCode).ConfigureAwait(true);
            var members = await _syncClient.FetchTeamMembersAsync(RemoteHostUrl, RemotePairingCode).ConfigureAwait(true);

            RemoteMembers.Clear();
            foreach (var m in members)
            {
                var label = m.IsLeader ? $"{m.Name} (领导)" : $"{m.Name} (下属)";
                RemoteMembers.Add(new AssigneeOptionViewModel(m.Id, label, m.Role));
            }

            SelectedRemoteMember = RemoteMembers.FirstOrDefault(m => m.Role == TeamRole.Member)
                ?? RemoteMembers.FirstOrDefault();

            SyncFeedbackMessage = $"已连上「{info.LeaderName}」的主机（共 {members.Count} 名成员），请选择你的下属身份后点击连接。";
        }
        catch (Exception ex)
        {
            SyncFeedbackMessage = $"连接主机失败：{ex.Message}";
        }
        finally
        {
            IsSyncBusy = false;
            OnPropertyChanged(nameof(CanConnectAsMember));
        }
    }

    [RelayCommand]
    private async Task ConnectAsMemberAsync()
    {
        if (SelectedRemoteMember?.MemberId is not { } memberId)
        {
            SyncFeedbackMessage = "请先拉取团队列表并选择你的成员身份。";
            return;
        }

        IsSyncBusy = true;
        SyncFeedbackMessage = null;
        try
        {
            if (_syncHost.IsRunning)
            {
                _syncHost.Stop();
            }

            var applied = await _syncClient
                .ConnectAndStartAsync(RemoteHostUrl, RemotePairingCode, memberId)
                .ConfigureAwait(true);

            _settings = _settings with
            {
                Team = _settings.Team with
                {
                    IsEnterpriseModeEnabled = true,
                    ActiveMemberId = memberId,
                    RemoteHostUrl = RemoteHostUrl.Trim(),
                    RemotePairingCode = RemotePairingCode.Trim(),
                },
            };
            await _saveTeamSettingsAsync(_settings).ConfigureAwait(true);

            SyncHostAndClientState();
            await LoadMembersAsync().ConfigureAwait(true);
            await _onRosterOrConnectionChangedAsync(memberId).ConfigureAwait(true);

            SyncFeedbackMessage = $"实时同步已建立！已同步 {applied.AddedCount} 条新任务，后续领导派发将自动实时到达。";
        }
        catch (Exception ex)
        {
            SyncFeedbackMessage = $"接入同步失败：{ex.Message}";
            SyncHostAndClientState();
        }
        finally
        {
            IsSyncBusy = false;
            OnPropertyChanged(nameof(CanConnectAsMember));
        }
    }

    [RelayCommand]
    private async Task DisconnectClientAsync()
    {
        _syncClient.Disconnect();
        SyncHostAndClientState();
        SyncFeedbackMessage = "已断开与领导主机的实时连接。";
        await _onRosterOrConnectionChangedAsync(null).ConfigureAwait(true);
    }

    private void SyncHostAndClientState()
    {
        IsHostRunning = _syncHost.IsRunning;
        IsClientConnected = _syncClient.IsConnected;
        HostAddressesText = IsHostRunning
            ? string.Join("   |   ", _syncHost.AccessibleUrls)
            : string.Empty;
    }
}
