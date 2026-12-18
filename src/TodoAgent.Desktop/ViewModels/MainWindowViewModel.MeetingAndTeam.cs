using CommunityToolkit.Mvvm.Input;
using TodoAgent.Agent.Speech;
using TodoAgent.Domain.Models;
using TodoAgent.Domain.Validation;
using TodoAgent.Infrastructure.Sync;

namespace TodoAgent.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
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
            await Team.StopEndpointsAndResetPersonaAsync().ConfigureAwait(true);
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
