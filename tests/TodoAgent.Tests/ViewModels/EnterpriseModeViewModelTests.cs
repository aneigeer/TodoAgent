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
    public async Task LeaderDelegationInlineReassignSubordinateGuardAndBatchUndo_ShouldWorkEndToEnd()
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
            Assert.False(vm.IsEnterpriseModeEnabled);

            // Enable Enterprise Mode -> seeds default 4-person team and selects Leader 林总监.
            await vm.ToggleEnterpriseModeCommand.ExecuteAsync(null);
            Assert.True(vm.IsEnterpriseModeEnabled);
            Assert.True(vm.IsEnterpriseLeader);
            Assert.Equal(4, vm.TeamMembers.Count);

            // Leader runs one-click AI delegation.
            await vm.RunSampleTeamDelegationCommand.ExecuteAsync(null);
            Assert.True(vm.HasPendingPlan);
            Assert.Equal(3, vm.ProposedActions.Count);
            Assert.All(vm.ProposedActions, p => Assert.True(p.CanPickAssignee));

            // Leader manually overrides the 3rd Diff card's assignee to 陈晓 before applying.
            var chenXiaoOption = vm.AssigneePickerOptions.First(a => a.DisplayName == "陈晓");
            vm.ProposedActions[2].SelectedAssignee = chenXiaoOption;

            await vm.ApplySelectedProposalsCommand.ExecuteAsync(null);
            Assert.False(vm.HasPendingPlan);
            Assert.Equal(3, vm.InboxCount);

            // Switch persona to Subordinate 陈晓 -> sees her 2 delegated tasks (1 matched + 1 reassigned).
            var chenXiao = vm.TeamMembers.First(m => m.Name == "陈晓");
            await vm.SwitchActiveMemberAsync(chenXiao.Id);

            Assert.True(vm.IsEnterpriseSubordinate);
            Assert.Equal(2, vm.Tasks.Count);
            Assert.All(vm.Tasks, t =>
            {
                Assert.Equal("陈晓", t.AssigneeName);
                Assert.True(t.IsDelegated);
            });

            // Subordinate guardrail: cannot delete Leader-delegated task.
            var delegatedTask = vm.Tasks[0];
            await vm.DeleteTaskCommand.ExecuteAsync(delegatedTask);
            Assert.Equal(2, vm.Tasks.Count);
            Assert.Contains("不可直接删除", vm.StatusMessage, StringComparison.Ordinal);

            // Switch back to Leader & Undo the entire delegation batch in one click.
            var leader = vm.TeamMembers.First(m => m.Name == "林总监");
            await vm.SwitchActiveMemberAsync(leader.Id);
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
