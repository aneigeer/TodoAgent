using TodoAgent.Desktop.Services;
using TodoAgent.Desktop.ViewModels;
using TodoAgent.Domain.Undo;
using TodoAgent.Infrastructure.Persistence;
using TodoAgent.Infrastructure.Settings;
using TodoAgent.Infrastructure.Sync;

namespace TodoAgent.Tests.ViewModels;

public sealed class EnterpriseModeViewModelTests
{
    private static readonly DateTimeOffset FixedUtc = new(2026, 12, 17, 6, 0, 0, TimeSpan.Zero);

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
            Assert.True(vm.IsEnterpriseModeEnabled);
            Assert.Empty(vm.TeamMembers);
            Assert.False(vm.IsEnterpriseLeader);

            // User creates their own Leader identity with a passcode via TeamSyncDialogViewModel.
            var dialogVm = vm.CreateTeamSyncDialogViewModel();
            Assert.NotNull(dialogVm);
            await dialogVm.LoadAsync();

            dialogVm.LeaderSetupName = "我自己";
            dialogVm.LeaderSetupSkills = "架构, 管理";
            dialogVm.LeaderSetupPasscode = "secret888";
            await dialogVm.CreateLeaderIdentityCommand.ExecuteAsync(null);

            Assert.True(dialogVm.CanManageTeam);
            Assert.True(vm.IsEnterpriseLeader);
            Assert.Equal("我自己", vm.ActiveTeamMember?.Name);

            // Lock Leader -> cannot manage team until correct passcode is entered.
            await dialogVm.LockLeaderCommand.ExecuteAsync(null);
            Assert.False(dialogVm.CanManageTeam);
            Assert.False(vm.IsEnterpriseLeader);

            dialogVm.UnlockPasscodeInput = "wrong-code";
            await dialogVm.UnlockLeaderCommand.ExecuteAsync(null);
            Assert.False(dialogVm.CanManageTeam);
            Assert.Contains("不正确", dialogVm.TeamErrorMessage, StringComparison.Ordinal);

            dialogVm.UnlockPasscodeInput = "secret888";
            await dialogVm.UnlockLeaderCommand.ExecuteAsync(null);
            Assert.True(dialogVm.CanManageTeam);
            Assert.True(vm.IsEnterpriseLeader);

            // Leader adds two real subordinates.
            dialogVm.NewMemberName = "小红";
            dialogVm.NewMemberSkills = "Avalonia, UI, 前端";
            await dialogVm.AddSubordinateCommand.ExecuteAsync(null);

            dialogVm.NewMemberName = "小刚";
            dialogVm.NewMemberSkills = "SQLite, 后端, AI";
            await dialogVm.AddSubordinateCommand.ExecuteAsync(null);

            Assert.Equal(3, vm.TeamMembers.Count);

            // Leader runs AI delegation, overrides 1 assignee inline, applies, and undoes batch.
            await vm.RunSampleTeamDelegationCommand.ExecuteAsync(null);
            Assert.True(vm.HasPendingPlan);
            Assert.Equal(3, vm.ProposedActions.Count);

            var xiaoHongOption = vm.AssigneePickerOptions.First(a => a.DisplayName == "小红");
            vm.ProposedActions[0].SelectedAssignee = xiaoHongOption;

            await vm.ApplySelectedProposalsCommand.ExecuteAsync(null);
            Assert.Equal(3, vm.InboxCount);

            await vm.UndoLatestCommand.ExecuteAsync(null);
            Assert.Equal(0, vm.InboxCount);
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
