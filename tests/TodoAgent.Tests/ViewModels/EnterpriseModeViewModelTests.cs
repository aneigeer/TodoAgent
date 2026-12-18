using TodoAgent.Desktop.Services;
using TodoAgent.Desktop.ViewModels;
using TodoAgent.Domain.Team;
using TodoAgent.Domain.Undo;
using TodoAgent.Infrastructure.Persistence;
using TodoAgent.Infrastructure.Settings;
using TodoAgent.Infrastructure.Sync;

namespace TodoAgent.Tests.ViewModels;

public sealed class EnterpriseModeViewModelTests
{
    private static readonly DateTimeOffset FixedUtc = new(2026, 12, 17, 6, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Member_PersonalNotesStayLocalAndVisible_AndDisablingStopsBothEndpoints()
    {
        var directory = Directory.CreateTempSubdirectory("todo-member-");
        try
        {
            using var leader = new SqliteTodoRepository("Data Source=:memory:");
            await leader.InitializeAsync();
            await leader.UpsertTeamMemberAsync(TeamMember.Create("组长", TeamRole.Leader, FixedUtc));
            using var remote = new LanTeamSyncHost(leader);
            await remote.StartAsync(0, "123456");
            using var repo = new SqliteTodoRepository("Data Source=:memory:");
            using var undo = new UndoService(repo);
            var settings = new AppSettingsStore(Path.Combine(directory.FullName, "settings.json"));
            using var factory = new AgentRunnerFactory(repo, settings, TimeProvider.System);
            using var host = new LanTeamSyncHost(repo);
            using var client = new LanTeamSyncClient(repo);
            using var vm = new MainWindowViewModel(repo, undo, settings, factory, syncHost: host, syncClient: client);
            await vm.InitializeAsync(seedIfEmpty: false);
            var (member, _) = await client.JoinAndStartAsync($"http://127.0.0.1:{remote.BoundPort}",
                "123456", "成员", [], TimeSpan.FromMinutes(5));
            await vm.ApplySettingsAsync(vm.CurrentSettings with
            {
                Team = new TeamSettings { IsEnterpriseModeEnabled = true, ActiveMemberId = member.MemberId },
            });
            await vm.RefreshTeamRosterAsync(member.MemberId);
            Assert.True(vm.Team.IsEnterpriseSubordinate);

            vm.TaskWorkspace.NewNoteBody = "个人记录";
            await vm.SaveNewNoteCommand.ExecuteAsync(null);
            Assert.Equal("个人记录", vm.TaskWorkspace.SelectedTask?.Title);
            vm.TaskWorkspace.EditNotes = "更新的个人记录";
            await vm.SaveSelectedTaskCommand.ExecuteAsync(null);
            vm.Meeting.MeetingTranscript = "私人纪要";
            await vm.SaveMeetingTranscriptAsNoteCommand.ExecuteAsync(null);
            Assert.Equal(2, vm.TaskWorkspace.InboxCount);
            Assert.Equal(2, vm.TaskWorkspace.Tasks.Count);
            Assert.Equal("私人纪要", vm.TaskWorkspace.EditNotes);
            Assert.Empty(await leader.ListAllTasksAsync());

            await host.StartAsync(0, "654321");
            await vm.ToggleEnterpriseModeCommand.ExecuteAsync(null);
            Assert.False(host.IsRunning);
            Assert.False(client.IsConnected);
            Assert.False(vm.Team.IsSyncActive);
            vm.TaskWorkspace.QuickAddTitle = "个人待办";
            await vm.QuickAddTaskCommand.ExecuteAsync(null);
            Assert.Empty(await leader.ListAllTasksAsync());
            await vm.ToggleEnterpriseModeCommand.ExecuteAsync(null);
            Assert.True(vm.Team.IsEnterpriseSubordinate);
            Assert.Equal(3, vm.TaskWorkspace.InboxCount);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact]
    public async Task UserDrivenLeaderOnboardingPasscodeLockAndDelegation_ShouldNotSeedFakeMembers()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"todoagent-ent-vm-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var timeProvider = new FixedTimeProvider(FixedUtc);
            using var repo = new SqliteTodoRepository("Data Source=:memory:");
            using var undo = new UndoService(repo);
            var settingsStore = new AppSettingsStore(Path.Combine(tempDir, "settings.json"));
            using var agentFactory = new AgentRunnerFactory(repo, settingsStore, timeProvider);
            using var syncHost = new LanTeamSyncHost(repo, timeProvider);
            using var syncClient = new LanTeamSyncClient(repo);

            using var vm = new MainWindowViewModel(
                repo,
                undo,
                settingsStore,
                agentFactory,
                timeProvider,
                logger: null,
                undoToastDuration: TimeSpan.FromSeconds(30),
                syncHost: syncHost,
                syncClient: syncClient);

            await vm.InitializeAsync(seedIfEmpty: false);

            // Enabling Enterprise Mode must NOT seed any fake preset team members.
            await vm.ToggleEnterpriseModeCommand.ExecuteAsync(null);
            Assert.True(vm.Team.IsEnterpriseModeEnabled);
            Assert.Empty(vm.Team.TeamMembers);
            Assert.False(vm.Team.IsEnterpriseLeader);

            // User creates their own Leader identity with a passcode via TeamSyncDialogViewModel.
            var dialogVm = vm.CreateTeamSyncDialogViewModel();
            Assert.NotNull(dialogVm);
            await dialogVm.LoadAsync();

            dialogVm.LeaderSetupName = "我自己";
            dialogVm.LeaderSetupSkills = "架构, 管理";
            dialogVm.LeaderSetupPasscode = "secret888";
            await dialogVm.CreateLeaderIdentityCommand.ExecuteAsync(null);

            Assert.True(dialogVm.CanManageTeam);
            Assert.True(vm.Team.IsEnterpriseLeader);
            Assert.Equal("我自己", vm.Team.ActiveTeamMember?.Name);

            // Lock Leader -> cannot manage team until correct passcode is entered.
            await dialogVm.LockLeaderCommand.ExecuteAsync(null);
            Assert.False(dialogVm.CanManageTeam);
            Assert.False(vm.Team.IsEnterpriseLeader);

            dialogVm.UnlockPasscodeInput = "wrong-code";
            await dialogVm.UnlockLeaderCommand.ExecuteAsync(null);
            Assert.False(dialogVm.CanManageTeam);
            Assert.Contains("不正确", dialogVm.TeamErrorMessage, StringComparison.Ordinal);

            dialogVm.UnlockPasscodeInput = "secret888";
            await dialogVm.UnlockLeaderCommand.ExecuteAsync(null);
            Assert.True(dialogVm.CanManageTeam);
            Assert.True(vm.Team.IsEnterpriseLeader);

            // Leader adds two real subordinates.
            dialogVm.NewMemberName = "小红";
            dialogVm.NewMemberSkills = "Avalonia, UI, 前端";
            await dialogVm.AddSubordinateCommand.ExecuteAsync(null);

            dialogVm.NewMemberName = "小刚";
            dialogVm.NewMemberSkills = "SQLite, 后端, AI";
            await dialogVm.AddSubordinateCommand.ExecuteAsync(null);

            Assert.Equal(3, vm.Team.TeamMembers.Count);

            // Leader runs AI delegation, overrides 1 assignee inline, applies, and undoes batch.
            await vm.RunSampleTeamDelegationCommand.ExecuteAsync(null);
            Assert.True(vm.Assistant.HasPendingPlan);
            Assert.Equal(3, vm.Assistant.ProposedActions.Count);

            var xiaoHongOption = vm.Team.AssigneePickerOptions.First(a => a.DisplayName == "小红");
            vm.Assistant.ProposedActions[0].SelectedAssignee = xiaoHongOption;

            await vm.ApplySelectedProposalsCommand.ExecuteAsync(null);
            Assert.Equal(3, vm.TaskWorkspace.InboxCount);

            await vm.UndoLatestCommand.ExecuteAsync(null);
            Assert.Equal(0, vm.TaskWorkspace.InboxCount);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }
}
