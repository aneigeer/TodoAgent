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

    [Fact]
    public async Task LanHost_ShouldBlockSameNameDeviceTakeover_InvalidateOldSession_AndSurviveRestart()
    {
        using var leaderRepo = new SqliteTodoRepository("Data Source=:memory:");
        using var memberRepo = new SqliteTodoRepository("Data Source=:memory:");
        using var attackerRepo = new SqliteTodoRepository("Data Source=:memory:");
        await leaderRepo.InitializeAsync();
        await memberRepo.InitializeAsync();
        await attackerRepo.InitializeAsync();

        var leader = TeamMember.Create("张经理", TeamRole.Leader, Now);
        await leaderRepo.UpsertTeamMemberAsync(leader);

        using var host = new LanTeamSyncHost(leaderRepo);
        host.Start(port: 0, pairingCode: "112233");
        var hostUrl = $"http://127.0.0.1:{host.BoundPort}";

        using var legitimateClient = new LanTeamSyncClient(memberRepo, deviceCredential: "legit-device-credential-123456");
        var (firstJoin, _) = await legitimateClient.JoinAndStartAsync(
            hostUrl, "112233", "周小雨", ["UI"], TimeSpan.FromMinutes(5));

        // Another device with the same pairing code CANNOT hijack "周小雨" by name (403 Forbidden).
        using var attackerClient = new LanTeamSyncClient(attackerRepo, deviceCredential: "attacker-device-credential-9999");
        var hijackEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            attackerClient.JoinAndStartAsync(hostUrl, "112233", "周小雨", ["UI"], TimeSpan.FromMinutes(5)));
        Assert.Contains("绑定其他设备", hijackEx.Message, StringComparison.Ordinal);

        // Same device rejoining rotates token and invalidates the old session token.
        var (secondJoin, _) = await legitimateClient.JoinAndStartAsync(
            hostUrl, "112233", "周小雨", ["UI", "Avalonia"], TimeSpan.FromMinutes(5));
        Assert.NotEqual(firstJoin.SessionToken, secondJoin.SessionToken);

        using var rawHttp = new HttpClient();
        using var oldTokenReq = new HttpRequestMessage(HttpMethod.Get, $"{hostUrl}/api/sync/snapshot?since=0");
        oldTokenReq.Headers.Add(TeamSyncMapper.MemberTokenHeader, firstJoin.SessionToken);
        using var oldTokenResp = await rawHttp.SendAsync(oldTokenReq);
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, oldTokenResp.StatusCode);

        // Host restart preserves persisted session in SQLite so subordinate does NOT get logged out.
        host.Stop();
        host.Start(port: 0, pairingCode: "112233");
        var restartedUrl = $"http://127.0.0.1:{host.BoundPort}";
        using var newTokenReq = new HttpRequestMessage(HttpMethod.Get, $"{restartedUrl}/api/sync/snapshot?since=0");
        newTokenReq.Headers.Add(TeamSyncMapper.MemberTokenHeader, secondJoin.SessionToken);
        using var newTokenResp = await rawHttp.SendAsync(newTokenReq);
        Assert.Equal(System.Net.HttpStatusCode.OK, newTokenResp.StatusCode);
    }

    [Fact]
    public async Task LanHost_TaskUpdate_ShouldEnforceStateTransitionsAndEnumValidationWithHttp400()
    {
        using var leaderRepo = new SqliteTodoRepository("Data Source=:memory:");
        using var memberRepo = new SqliteTodoRepository("Data Source=:memory:");
        await leaderRepo.InitializeAsync();
        await memberRepo.InitializeAsync();

        var leader = TeamMember.Create("张经理", TeamRole.Leader, Now);
        await leaderRepo.UpsertTeamMemberAsync(leader);

        using var host = new LanTeamSyncHost(leaderRepo);
        host.Start(port: 0, pairingCode: "334455");
        var hostUrl = $"http://127.0.0.1:{host.BoundPort}";

        using var client = new LanTeamSyncClient(memberRepo);
        var (joined, _) = await client.JoinAndStartAsync(hostUrl, "334455", "小陈", ["QA"], TimeSpan.FromMinutes(5));

        var archivedTask = TodoItem.Create(
            "已归档任务", Now, assigneeId: joined.MemberId, assigneeName: joined.MemberName,
            assignedById: leader.Id, assignedByName: leader.Name);
        archivedTask.Archive(Now.AddMinutes(1));
        await leaderRepo.AddAsync(archivedTask);

        using var rawHttp = new HttpClient();

        // 1. Illegal state transition Archived -> Completed must return HTTP 400.
        var illegalDto = TeamSyncMapper.ToDto(archivedTask) with { Status = TodoStatus.Completed };
        var illegalJson = System.Text.Json.JsonSerializer.Serialize(
            new SyncTaskUpdateRequest(illegalDto),
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        using var illegalReq = new HttpRequestMessage(HttpMethod.Post, $"{hostUrl}/api/sync/task-update")
        {
            Content = new StringContent(illegalJson, System.Text.Encoding.UTF8, "application/json"),
        };
        illegalReq.Headers.Add(TeamSyncMapper.MemberTokenHeader, joined.SessionToken);
        using var illegalResp = await rawHttp.SendAsync(illegalReq);
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, illegalResp.StatusCode);

        // 2. Undefined enum value must return HTTP 400 (not crash/disconnect).
        var badEnumDto = TeamSyncMapper.ToDto(archivedTask) with { Status = (TodoStatus)999 };
        var badEnumJson = System.Text.Json.JsonSerializer.Serialize(
            new SyncTaskUpdateRequest(badEnumDto),
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        using var badEnumReq = new HttpRequestMessage(HttpMethod.Post, $"{hostUrl}/api/sync/task-update")
        {
            Content = new StringContent(badEnumJson, System.Text.Encoding.UTF8, "application/json"),
        };
        badEnumReq.Headers.Add(TeamSyncMapper.MemberTokenHeader, joined.SessionToken);
        using var badEnumResp = await rawHttp.SendAsync(badEnumReq);
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, badEnumResp.StatusCode);
    }

    [Fact]
    public async Task LanHost_ShouldRejectTruncatedBodyAndRateLimitRepeatedPairingFailures()
    {
        using var leaderRepo = new SqliteTodoRepository("Data Source=:memory:");
        await leaderRepo.InitializeAsync();
        var clock = new MutableTimeProvider(Now);

        using var host = new LanTeamSyncHost(leaderRepo, timeProvider: clock, maxPairingFailures: 3);
        host.Start(port: 0, pairingCode: "778899");
        var hostUrl = $"http://127.0.0.1:{host.BoundPort}";

        // 1. Truncated HTTP body (claims Content-Length: 200 but disconnects after 10 bytes) must be rejected.
        using (var tcp = new System.Net.Sockets.TcpClient())
        {
            await tcp.ConnectAsync(System.Net.IPAddress.Loopback, host.BoundPort);
            await using var stream = tcp.GetStream();
            var rawRequest =
                "POST /api/team/join HTTP/1.1\r\n" +
                $"Host: 127.0.0.1:{host.BoundPort}\r\n" +
                $"{TeamSyncMapper.PairingCodeHeader}: 778899\r\n" +
                "Content-Length: 200\r\n\r\n" +
                "{\"memberNa";
            var bytes = System.Text.Encoding.ASCII.GetBytes(rawRequest);
            await stream.WriteAsync(bytes);
            await stream.FlushAsync();
            tcp.Client.Shutdown(System.Net.Sockets.SocketShutdown.Send);

            var readBuf = new byte[256];
            var received = await stream.ReadAsync(readBuf);
            Assert.Equal(0, received); // Server closed cleanly without applying truncated request.
        }

        Assert.Empty(await leaderRepo.ListTeamMembersAsync(activeOnly: false));

        // 2. Repeated wrong pairing codes trigger HTTP 429 lockout and recover after lockout expires.
        using var rawHttp = new HttpClient();
        for (var i = 0; i < 3; i++)
        {
            using var badReq = new HttpRequestMessage(HttpMethod.Get, $"{hostUrl}/api/health");
            badReq.Headers.Add(TeamSyncMapper.PairingCodeHeader, "000000");
            using var badResp = await rawHttp.SendAsync(badReq);
            Assert.Equal(System.Net.HttpStatusCode.Unauthorized, badResp.StatusCode);
        }

        using (var lockedReq = new HttpRequestMessage(HttpMethod.Get, $"{hostUrl}/api/health"))
        {
            lockedReq.Headers.Add(TeamSyncMapper.PairingCodeHeader, "778899");
            using var lockedResp = await rawHttp.SendAsync(lockedReq);
            Assert.Equal(System.Net.HttpStatusCode.TooManyRequests, lockedResp.StatusCode);
        }

        clock.Advance(TimeSpan.FromSeconds(35));
        using (var recoveredReq = new HttpRequestMessage(HttpMethod.Get, $"{hostUrl}/api/health"))
        {
            recoveredReq.Headers.Add(TeamSyncMapper.PairingCodeHeader, "778899");
            using var recoveredResp = await rawHttp.SendAsync(recoveredReq);
            Assert.Equal(System.Net.HttpStatusCode.OK, recoveredResp.StatusCode);
        }
    }

    [Fact]
    public async Task LanClient_PullShouldNotOverwriteNewerLocalEdit_AndShouldSerializeConcurrentPulls()
    {
        using var leaderRepo = new SqliteTodoRepository("Data Source=:memory:");
        using var memberRepo = new SqliteTodoRepository("Data Source=:memory:");
        await leaderRepo.InitializeAsync();
        await memberRepo.InitializeAsync();

        var clock = new MutableTimeProvider(Now);
        var leader = TeamMember.Create("张经理", TeamRole.Leader, Now);
        await leaderRepo.UpsertTeamMemberAsync(leader);

        using var host = new LanTeamSyncHost(leaderRepo, timeProvider: clock);
        host.Start(port: 0, pairingCode: "556677");
        var hostUrl = $"http://127.0.0.1:{host.BoundPort}";

        using var client = new LanTeamSyncClient(memberRepo);
        var (joined, _) = await client.JoinAndStartAsync(hostUrl, "556677", "林雪", ["Backend"], TimeSpan.FromMinutes(5));

        var task = TodoItem.Create(
            "接口压测", Now, notes: "初始备注",
            assigneeId: joined.MemberId, assigneeName: joined.MemberName,
            assignedById: leader.Id, assignedByName: leader.Name);
        await leaderRepo.AddAsync(task);
        host.NotifyLocalDataChanged();
        await client.PullNowAsync();

        // Subordinate edits locally at Now + 10 min without pushing yet (simulating offline/pending edit).
        var localCopy = (await memberRepo.GetByIdAsync(task.Id))!;
        localCopy.UpdateDetails(Now.AddMinutes(10), notes: "下属本地较新修改");
        await memberRepo.UpdateAsync(localCopy);
        client.MarkLocalChangePending(localCopy.Id);

        // Leader modifies an unrelated field at Now + 2 min (older than subordinate's local edit).
        var leaderCopy = (await leaderRepo.GetByIdAsync(task.Id))!;
        leaderCopy.UpdateDetails(Now.AddMinutes(2), notes: "领导旧快照");
        await leaderRepo.UpdateAsync(leaderCopy);
        host.NotifyLocalDataChanged();

        // Concurrent PullNowAsync calls must serialize cleanly, flush pending local edit, and NEVER overwrite local edit with older snapshot.
        await Task.WhenAll(client.PullNowAsync(), client.PullNowAsync(), client.PullNowAsync());

        var afterLocal = (await memberRepo.GetByIdAsync(task.Id))!;
        Assert.Equal("下属本地较新修改", afterLocal.Notes);
        var afterLeader = (await leaderRepo.GetByIdAsync(task.Id))!;
        Assert.Equal("下属本地较新修改", afterLeader.Notes);
    }

    private sealed class MutableTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset _utc = initialUtc;

        public void Advance(TimeSpan delta) => _utc += delta;

        public override DateTimeOffset GetUtcNow() => _utc;

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }
}
