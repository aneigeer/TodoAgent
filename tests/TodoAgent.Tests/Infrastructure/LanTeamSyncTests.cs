using TodoAgent.Domain.Models;
using TodoAgent.Domain.Team;
using TodoAgent.Infrastructure.Persistence;
using TodoAgent.Infrastructure.Sync;

namespace TodoAgent.Tests.Infrastructure;

public sealed class LanTeamSyncTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 6, 0, 0, TimeSpan.Zero);

    [Fact]
    public void LeaderPasscodeHasher_ShouldHashWithRandomSaltAndVerifyConstantTime()
    {
        var hash1 = LeaderPasscodeHasher.HashPasscode("my-leader-pin-99");
        var hash2 = LeaderPasscodeHasher.HashPasscode("my-leader-pin-99");

        Assert.NotEqual(hash1, hash2); // Random salt each time.
        Assert.DoesNotContain("my-leader-pin-99", hash1, StringComparison.Ordinal);
        Assert.True(LeaderPasscodeHasher.VerifyPasscode("my-leader-pin-99", hash1));
        Assert.False(LeaderPasscodeHasher.VerifyPasscode("wrong-pin", hash1));
        Assert.False(LeaderPasscodeHasher.VerifyPasscode("", hash1));
        Assert.Throws<ArgumentException>(() => LeaderPasscodeHasher.HashPasscode("123"));
    }

    [Fact]
    public async Task LanHostAndClient_ShouldAuthenticateSelfRegisterBlockLeaderSpoofingAndSyncInRealTime()
    {
        using var leaderRepo = new SqliteTodoRepository("Data Source=:memory:");
        using var memberRepo = new SqliteTodoRepository("Data Source=:memory:");
        await leaderRepo.InitializeAsync();
        await memberRepo.InitializeAsync();

        // User creates their own Leader & a teammate explicitly (no hardcoded seed).
        var leader = TeamMember.Create("张经理", TeamRole.Leader, Now, ["架构", "评审"]);
        var bob = TeamMember.Create("李工", TeamRole.Member, Now, ["SQLite", "后端"]);
        await leaderRepo.UpsertTeamMemberAsync(leader);
        await leaderRepo.UpsertTeamMemberAsync(bob);

        using var host = new LanTeamSyncHost(leaderRepo);
        host.Start(port: 0, pairingCode: "654321");
        var hostUrl = $"http://127.0.0.1:{host.BoundPort}";

        using var client = new LanTeamSyncClient(memberRepo);

        // 1. Wrong pairing code rejected with 401.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.FetchHealthAsync(hostUrl, "000000"));

        // 2. External client CANNOT impersonate the Leader by joining with Leader's name (403 Forbidden).
        var spoofEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.JoinAndStartAsync(hostUrl, "654321", "张经理", ["架构"]));
        Assert.Contains("冒充领导", spoofEx.Message, StringComparison.Ordinal);

        // 3. Subordinate registers with their own real name & skills and receives server-issued SessionToken.
        RemoteMemberJoinedEventArgs? joinedEvent = null;
        host.RemoteMemberJoined += (_, e) => joinedEvent = e;

        var (joined, _) = await client.JoinAndStartAsync(
            hostUrl,
            "654321",
            "周小雨",
            ["Avalonia", "UI"],
            TimeSpan.FromMinutes(5));

        Assert.Equal("周小雨", joined.MemberName);
        Assert.Equal("张经理", joined.LeaderName);
        Assert.False(string.IsNullOrWhiteSpace(joined.SessionToken));
        Assert.NotNull(joinedEvent);
        Assert.Equal("周小雨", joinedEvent.MemberName);

        // 4. Leader dispatches 1 task to 周小雨 and 1 task to 李工.
        var zhouTask = TodoItem.Create(
            "走查 Avalonia 深浅色主题",
            Now,
            priority: TodoPriority.High,
            assigneeId: joined.MemberId,
            assigneeName: joined.MemberName,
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

        await leaderRepo.AddAsync(zhouTask);
        await leaderRepo.AddAsync(bobTask);
        host.NotifyLocalDataChanged();

        // 5. 周小雨 pulls via server-issued SessionToken -> receives ONLY her task.
        var applied = await client.PullNowAsync();
        Assert.Equal(1, applied.AddedCount);
        Assert.Single(applied.NewlyDelegatedTitles);
        Assert.Equal("走查 Avalonia 深浅色主题", applied.NewlyDelegatedTitles[0]);

        var memberTasks = await memberRepo.ListAllTasksAsync();
        var syncedTask = Assert.Single(memberTasks);
        Assert.Equal(zhouTask.Id, syncedTask.Id);
        Assert.Equal("张经理", syncedTask.AssignedByName);

        // 6. 周小雨 completes her task and pushes back -> Leader DB updates & event fires.
        RemoteTaskUpdatedEventArgs? observedRemoteEvent = null;
        host.RemoteTaskUpdated += (_, args) => observedRemoteEvent = args;

        var nextTask = TodoItem.Create("新增派发", Now, assigneeId: joined.MemberId,
            assigneeName: joined.MemberName, assignedById: leader.Id, assignedByName: leader.Name);
        await leaderRepo.AddAsync(nextTask);
        host.NotifyLocalDataChanged();

        syncedTask.Complete(Now.AddMinutes(5));
        await memberRepo.UpdateAsync(syncedTask);
        Assert.True(await client.PushTaskUpdateAsync(syncedTask));

        await client.PullNowAsync();
        Assert.NotNull(await memberRepo.GetByIdAsync(nextTask.Id));
        await leaderRepo.DeleteAsync(nextTask.Id);

        var leaderView = await leaderRepo.GetByIdAsync(zhouTask.Id);
        Assert.NotNull(leaderView);
        Assert.Equal(TodoStatus.Completed, leaderView.Status);
        Assert.NotNull(observedRemoteEvent);
        Assert.Equal("周小雨", observedRemoteEvent.ActorName);

        // 7. Cross-member tampering blocked (周小雨 cannot update 李工's task).
        bobTask.Complete(Now.AddMinutes(6));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.PushTaskUpdateAsync(bobTask));

        // 8. Forged/missing session token rejected with 401.
        using var rawHttp = new HttpClient();
        using var forgedReq = new HttpRequestMessage(HttpMethod.Get, $"{hostUrl}/api/sync/snapshot?since=0");
        forgedReq.Headers.Add(TeamSyncMapper.MemberTokenHeader, "forged-token-123");
        using var forgedResp = await rawHttp.SendAsync(forgedReq);
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, forgedResp.StatusCode);

        // 9. Leader retracts delegated task -> subordinate next pull removes it.
        await leaderRepo.DeleteAsync(zhouTask.Id);
        host.NotifyLocalDataChanged();
        await client.PullNowAsync();
        Assert.Empty(await memberRepo.ListAllTasksAsync());
    }
}
