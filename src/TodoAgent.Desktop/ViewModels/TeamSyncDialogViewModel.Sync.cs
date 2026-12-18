using CommunityToolkit.Mvvm.Input;
using TodoAgent.Infrastructure.Settings;
using TodoAgent.Infrastructure.Sync;

namespace TodoAgent.Desktop.ViewModels;

public sealed partial class TeamSyncDialogViewModel
{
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

            await SaveTeamSettingsAsync(t => t with
            {
                IsEnterpriseModeEnabled = true,
                SyncPort = HostPort,
                HostPairingCode = HostPairingCode,
            }).ConfigureAwait(true);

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

            var deviceSecret = string.IsNullOrWhiteSpace(_settings.Team.ClientDeviceSecret)
                ? LeaderPasscodeHasher.GenerateSessionToken()
                : _settings.Team.ClientDeviceSecret;
            var (joined, initialSync) = await _syncClient.JoinAndStartAsync(
                RemoteHostUrl,
                RemotePairingCode,
                JoinMemberName,
                ParseSkills(JoinMemberSkills),
                deviceCredential: deviceSecret,
                expectedCertificateFingerprint: string.IsNullOrWhiteSpace(_settings.Team.RemoteCertificateFingerprint)
                    ? null
                    : _settings.Team.RemoteCertificateFingerprint).ConfigureAwait(true);

            IsLeaderUnlocked = false;
            await SaveTeamSettingsAsync(t => t with
            {
                IsEnterpriseModeEnabled = true,
                WorkspaceRole = WorkspaceTeamRole.Member,
                ActiveMemberId = joined.MemberId,
                RemoteHostUrl = RemoteHostUrl.Trim(),
                RemotePairingCode = RemotePairingCode.Trim(),
                RemoteSessionToken = joined.SessionToken,
                ClientDeviceSecret = deviceSecret,
                RemoteCertificateFingerprint = _syncClient.PinnedCertificateFingerprint ?? t.RemoteCertificateFingerprint,
            }).ConfigureAwait(true);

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
}
