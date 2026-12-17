using TodoAgent.Domain.Models;
using TodoAgent.Domain.Team;
using TodoAgent.Infrastructure.Persistence;
using TodoAgent.Infrastructure.Sync;

namespace TodoAgent.Tests.Infrastructure;

public sealed class LanTeamSyncTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 6, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task LanHostAndClient_ShouldAuthenticateDispatchIsolateAndSyncCompletionInRealTime()
    {
        using var leaderRepo = new SqliteTodoRepository("Data Source=:memory:");
        using var memberRepo = new SqliteTodoRepository("Data Source=:memory:");
        await leaderRepo.InitializeAsync();
        await memberRepo.InitializeAsync();

        await SampleDataSeeder.SeedDefaultTeamIfEmptyAsync(leaderRepo, Now);
        var members = await leaderRepo.ListTeamMembersAsync();
        var leader = members.First(m => m.IsLeader);
        var alice = members.First(m => m.Name == "陈晓");
        var bob = members.First(m => m.Name == "王博");

        using var host = new LanTeamSyncHost(leaderRepo);
        host.Start(port: 0, pairingCode: "654321");
        Assert.True(host.IsRunning);
        Assert.True(host.BoundPort > 0);

        var hostUrl = $"http://127.0.0.1:{host.BoundPort}";
        using var client = new LanTeamSyncClient(memberRepo);

        // Wrong pairing code must be rejected with 401.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.FetchHealthAsync(hostUrl, "000000"));

        // Correct pairing code returns server info & roster.
        var info = await client.FetchHealthAsync(hostUrl, "654321");
        Assert.Equal("林总监", info.LeaderName);
        Assert.Equal(4, info.MemberCount);

        var remoteRoster = await client.FetchTeamMembersAsync(hostUrl, "654321");
        Assert.Equal(4, remoteRoster.Count);

        // Leader dispatches 1 task to 陈晓 and 1 task to 王博.
        var aliceTask = TodoItem.Create(
            "走查 Avalonia 深浅色主题",
            Now,
            priority: TodoPriority.High,
            assigneeId: alice.Id,
            assigneeName: alice.Name,
            assignedById: leader.Id,
            assignedByName: leader.Name);

        var bobTask = TodoItem.Create(
            "压测 SQLite FTS5 查询",
            Now,
            priority: TodoPriority.Urgent,
            assigneeId: bob.Id,
            assigneeName: bob.Name,
            assignedById: leader.Id,
            assignedByName: leader.Name);

        await leaderRepo.AddAsync(aliceTask);
        await leaderRepo.AddAsync(bobTask);
        host.NotifyLocalDataChanged();

        // 陈晓 connects and pulls: must receive ONLY her task (scoped by memberId).
        var applied = await client.ConnectAndStartAsync(hostUrl, "654321", alice.Id, TimeSpan.FromMinutes(5));
        Assert.Equal(1, applied.AddedCount);
        Assert.Single(applied.NewlyDelegatedTitles);
        Assert.Equal("走查 Avalonia 深浅色主题", applied.NewlyDelegatedTitles[0]);

        var memberTasks = await memberRepo.ListAllTasksAsync();
        var syncedTask = Assert.Single(memberTasks);
        Assert.Equal(aliceTask.Id, syncedTask.Id);
        Assert.Equal("林总监", syncedTask.AssignedByName);

        // 陈晓 completes her task and pushes update back to Leader Host.
        RemoteTaskUpdatedEventArgs? observedRemoteEvent = null;
        host.RemoteTaskUpdated += (_, args) => observedRemoteEvent = args;

        syncedTask.Complete(Now.AddMinutes(5));
        await memberRepo.UpdateAsync(syncedTask);
        var pushed = await client.PushTaskUpdateAsync(syncedTask);
        Assert.True(pushed);

        var leaderViewOfTask = await leaderRepo.GetByIdAsync(aliceTask.Id);
        Assert.NotNull(leaderViewOfTask);
        Assert.Equal(TodoStatus.Completed, leaderViewOfTask.Status);
        Assert.NotNull(observedRemoteEvent);
        Assert.Equal("陈晓", observedRemoteEvent.ActorName);
        Assert.Equal(TodoStatus.Completed, observedRemoteEvent.Status);

        // Role guardrail: 陈晓 cannot push updates to 王博's task.
        bobTask.Complete(Now.AddMinutes(6));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.PushTaskUpdateAsync(bobTask));

        // Leader retracts 陈晓's task -> subordinate next pull removes it locally.
        await leaderRepo.DeleteAsync(aliceTask.Id);
        host.NotifyLocalDataChanged();
        await client.PullNowAsync();
        Assert.Empty(await memberRepo.ListAllTasksAsync());
    }
}
