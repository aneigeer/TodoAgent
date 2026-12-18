using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TodoAgent.Domain.Models;
using TodoAgent.Domain.Team;
using TodoAgent.Infrastructure.Persistence;
using TodoAgent.Infrastructure.Sync;

namespace TodoAgent.Tests.Infrastructure;

public sealed class LanTeamSyncTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 6, 0, 0, TimeSpan.Zero);
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private static HttpClient CreatePinnedHttpClient(string expectedSha256Fingerprint)
    {
        var handler = new SocketsHttpHandler
        {
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, cert, _, _) =>
                    cert is not null
                    && string.Equals(
                        Convert.ToHexString(cert.GetCertHash(HashAlgorithmName.SHA256)),
                        expectedSha256Fingerprint,
                        StringComparison.OrdinalIgnoreCase),
            },
        };
        return new HttpClient(handler, disposeHandler: true);
    }

    [Fact]
    public void LeaderPasscodeHasher_ShouldHashWithRandomSaltAndVerifyConstantTime()
    {
        var hash1 = LeaderPasscodeHasher.HashPasscode("my-leader-pin-99");
        var hash2 = LeaderPasscodeHasher.HashPasscode("my-leader-pin-99");

        Assert.NotEqual(hash1, hash2);
        Assert.DoesNotContain("my-leader-pin-99", hash1, StringComparison.Ordinal);
        Assert.True(LeaderPasscodeHasher.VerifyPasscode("my-leader-pin-99", hash1));
        Assert.False(LeaderPasscodeHasher.VerifyPasscode("wrong-pin", hash1));
        Assert.False(LeaderPasscodeHasher.VerifyPasscode("", hash1));
        Assert.Throws<ArgumentException>(() => LeaderPasscodeHasher.HashPasscode("123"));
    }

    [Fact]
    public async Task LanHostAndClient_ShouldAuthenticateOverHttpsWithCertPinningAndSyncInRealTime()
    {
        using var leaderRepo = new SqliteTodoRepository("Data Source=:memory:");
        using var memberRepo = new SqliteTodoRepository("Data Source=:memory:");
        await leaderRepo.InitializeAsync();
        await memberRepo.InitializeAsync();

        var leader = TeamMember.Create("张经理", TeamRole.Leader, Now, ["架构", "评审"]);
        var bob = TeamMember.Create("李工", TeamRole.Member, Now, ["SQLite", "后端"]);
        await leaderRepo.UpsertTeamMemberAsync(leader);
        await leaderRepo.UpsertTeamMemberAsync(bob);

        using var host = new LanTeamSyncHost(leaderRepo);
        await host.StartAsync(port: 0, pairingCode: "654321");
        Assert.False(string.IsNullOrWhiteSpace(host.CertificateFingerprint));
        var hostUrl = $"https://127.0.0.1:{host.BoundPort}";

        // Wrong certificate fingerprint MUST be rejected by TLS pinning.
        using (var wrongPinClient = new LanTeamSyncClient(memberRepo, expectedCertificateFingerprint: new string('0', 64)))
        {
            await Assert.ThrowsAsync<HttpRequestException>(() => wrongPinClient.FetchHealthAsync(hostUrl, "654321"));
        }

        using var client = new LanTeamSyncClient(memberRepo, expectedCertificateFingerprint: host.CertificateFingerprint);

        // 1. Wrong pairing code rejected with 401.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.FetchHealthAsync(hostUrl, "000000"));

        // 2. External client CANNOT impersonate the Leader by joining with Leader's name (403 Forbidden).
        var spoofEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.JoinAndStartAsync(hostUrl, "654321", "张经理", ["架构"]));
        Assert.Contains("冒充领导", spoofEx.Message, StringComparison.Ordinal);

        // 3. Subordinate registers with their own real name & skills and receives server-issued SessionToken.
        var joinedEventTcs = new TaskCompletionSource<RemoteMemberJoinedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.RemoteMemberJoined += (_, e) => joinedEventTcs.TrySetResult(e);

        var (joined, _) = await client.JoinAndStartAsync(
            hostUrl,
            "654321",
            "周小雨",
            ["Avalonia", "UI"],
            TimeSpan.FromMinutes(5));

        Assert.Equal("周小雨", joined.MemberName);
        Assert.Equal("张经理", joined.LeaderName);
        Assert.False(string.IsNullOrWhiteSpace(joined.SessionToken));
        var joinedEvent = await joinedEventTcs.Task.WaitAsync(TimeSpan.FromSeconds(2));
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
        host.NotifyLocalDataChanged(joined.MemberId);
        host.NotifyLocalDataChanged(bob.Id);

        // 5. 周小雨 pulls via server-issued SessionToken -> receives ONLY her task.
        var applied = await client.PullNowAsync();
        Assert.Equal(1, applied.AddedCount);
        Assert.Single(applied.NewlyDelegatedTitles);
        Assert.Equal("走查 Avalonia 深浅色主题", applied.NewlyDelegatedTitles[0]);

        var memberTasks = await memberRepo.ListAllTasksAsync();
        var syncedTask = Assert.Single(memberTasks);
        Assert.Equal(zhouTask.Id, syncedTask.Id);
        Assert.Equal("张经理", syncedTask.AssignedByName);

        // 6. 周小雨 completes her task and pushes back -> Leader DB updates & post-response event fires.
        var taskEventTcs = new TaskCompletionSource<RemoteTaskUpdatedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.RemoteTaskUpdated += (_, args) => taskEventTcs.TrySetResult(args);

        var nextTask = TodoItem.Create("新增派发", Now, assigneeId: joined.MemberId,
            assigneeName: joined.MemberName, assignedById: leader.Id, assignedByName: leader.Name);
        await leaderRepo.AddAsync(nextTask);
        host.NotifyLocalDataChanged(joined.MemberId);

        syncedTask.Complete(Now.AddMinutes(5));
        await memberRepo.UpdateAsync(syncedTask);
        Assert.True(await client.PushTaskUpdateAsync(syncedTask));

        await client.PullNowAsync();
        Assert.NotNull(await memberRepo.GetByIdAsync(nextTask.Id));
        await leaderRepo.DeleteAsync(nextTask.Id);

        var leaderView = await leaderRepo.GetByIdAsync(zhouTask.Id);
        Assert.NotNull(leaderView);
        Assert.Equal(TodoStatus.Completed, leaderView.Status);
        var observedRemoteEvent = await taskEventTcs.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("周小雨", observedRemoteEvent.ActorName);

        // 7. Cross-member tampering blocked (周小雨 cannot update 李工's task).
        bobTask.Complete(Now.AddMinutes(6));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.PushTaskUpdateAsync(bobTask));

        // 8. Forged/missing session token rejected with 401.
        using var rawHttp = CreatePinnedHttpClient(host.CertificateFingerprint);
        using var forgedReq = new HttpRequestMessage(HttpMethod.Get, $"{hostUrl}/api/sync/snapshot?since=0");
        forgedReq.Headers.Add(TeamSyncMapper.MemberTokenHeader, "forged-token-123");
        using var forgedResp = await rawHttp.SendAsync(forgedReq);
        Assert.Equal(HttpStatusCode.Unauthorized, forgedResp.StatusCode);

        // 9. Leader retracts delegated task -> subordinate next pull removes it.
        await leaderRepo.DeleteAsync(zhouTask.Id);
        host.NotifyLocalDataChanged(joined.MemberId);
        await client.PullNowAsync();
        Assert.Empty(await memberRepo.ListAllTasksAsync());
    }

    [Fact]
    public async Task LanHost_ShouldBlockSameNameDeviceTakeover_EnforceSessionTtl_AndSurviveRestart()
    {
        using var leaderRepo = new SqliteTodoRepository("Data Source=:memory:");
        using var memberRepo = new SqliteTodoRepository("Data Source=:memory:");
        using var attackerRepo = new SqliteTodoRepository("Data Source=:memory:");
        await leaderRepo.InitializeAsync();
        await memberRepo.InitializeAsync();
        await attackerRepo.InitializeAsync();

        var clock = new MutableTimeProvider(Now);
        var leader = TeamMember.Create("张经理", TeamRole.Leader, Now);
        await leaderRepo.UpsertTeamMemberAsync(leader);

        using var host = new LanTeamSyncHost(leaderRepo, timeProvider: clock, sessionTtl: TimeSpan.FromHours(2));
        await host.StartAsync(port: 0, pairingCode: "112233");
        var hostUrl = $"https://127.0.0.1:{host.BoundPort}";

        using var legitimateClient = new LanTeamSyncClient(
            memberRepo,
            deviceCredential: "legit-device-credential-123456",
            expectedCertificateFingerprint: host.CertificateFingerprint);
        var (firstJoin, _) = await legitimateClient.JoinAndStartAsync(
            hostUrl, "112233", "周小雨", ["UI"], TimeSpan.FromMinutes(5));

        // Another device with the same pairing code CANNOT hijack "周小雨" by name (403 Forbidden).
        using var attackerClient = new LanTeamSyncClient(
            attackerRepo,
            deviceCredential: "attacker-device-credential-9999",
            expectedCertificateFingerprint: host.CertificateFingerprint);
        var hijackEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            attackerClient.JoinAndStartAsync(hostUrl, "112233", "周小雨", ["UI"], TimeSpan.FromMinutes(5)));
        Assert.Contains("绑定其他设备", hijackEx.Message, StringComparison.Ordinal);

        // Same device rejoining rotates token and invalidates the old session token.
        var (secondJoin, _) = await legitimateClient.JoinAndStartAsync(
            hostUrl, "112233", "周小雨", ["UI", "Avalonia"], TimeSpan.FromMinutes(5));
        Assert.NotEqual(firstJoin.SessionToken, secondJoin.SessionToken);

        using (var rawHttp = CreatePinnedHttpClient(host.CertificateFingerprint))
        {
            using var oldTokenReq = new HttpRequestMessage(HttpMethod.Get, $"{hostUrl}/api/sync/snapshot?since=0");
            oldTokenReq.Headers.Add(TeamSyncMapper.MemberTokenHeader, firstJoin.SessionToken);
            using var oldTokenResp = await rawHttp.SendAsync(oldTokenReq);
            Assert.Equal(HttpStatusCode.Unauthorized, oldTokenResp.StatusCode);
        }

        // Host restart preserves persisted session in SQLite so subordinate does NOT get logged out.
        await host.StopAsync();
        await host.StartAsync(port: 0, pairingCode: "112233");
        var restartedUrl = $"https://127.0.0.1:{host.BoundPort}";

        using (var restartedHttp = CreatePinnedHttpClient(host.CertificateFingerprint))
        {
            using var validReq = new HttpRequestMessage(HttpMethod.Get, $"{restartedUrl}/api/sync/snapshot?since=0");
            validReq.Headers.Add(TeamSyncMapper.MemberTokenHeader, secondJoin.SessionToken);
            using var validResp = await restartedHttp.SendAsync(validReq);
            Assert.Equal(HttpStatusCode.OK, validResp.StatusCode);

            // Advance past Session TTL -> server must reject expired token with 401.
            clock.Advance(TimeSpan.FromHours(3));
            using var expiredReq = new HttpRequestMessage(HttpMethod.Get, $"{restartedUrl}/api/sync/snapshot?since=0");
            expiredReq.Headers.Add(TeamSyncMapper.MemberTokenHeader, secondJoin.SessionToken);
            using var expiredResp = await restartedHttp.SendAsync(expiredReq);
            Assert.Equal(HttpStatusCode.Unauthorized, expiredResp.StatusCode);
        }
    }

    [Fact]
    public async Task LanHost_ConcurrentSameNameJoin_ShouldPreventToctouDuplicates()
    {
        using var leaderRepo = new SqliteTodoRepository("Data Source=:memory:");
        await leaderRepo.InitializeAsync();
        await leaderRepo.UpsertTeamMemberAsync(TeamMember.Create("张经理", TeamRole.Leader, Now));

        using var host = new LanTeamSyncHost(leaderRepo);
        await host.StartAsync(port: 0, pairingCode: "998877");
        var hostUrl = $"https://127.0.0.1:{host.BoundPort}";

        // 8 concurrent joins with the same name and different devices: only 1 may succeed; others get 403.
        using var http = CreatePinnedHttpClient(host.CertificateFingerprint);
        var tasks = Enumerable.Range(0, 8).Select(async i =>
        {
            var payload = JsonSerializer.Serialize(
                new SyncJoinRequest("并发成员", ["Backend"], $"device-secret-unique-{i:D4}-abcdef"),
                WebJson);
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{hostUrl}/api/team/join")
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json"),
            };
            req.Headers.Add(TeamSyncMapper.PairingCodeHeader, "998877");
            using var resp = await http.SendAsync(req);
            return resp.StatusCode;
        });

        var results = await Task.WhenAll(tasks);
        Assert.Equal(1, results.Count(s => s == HttpStatusCode.OK));
        Assert.Equal(7, results.Count(s => s == HttpStatusCode.Forbidden));

        var members = await leaderRepo.ListTeamMembersAsync(activeOnly: false);
        Assert.Single(members, m => m.Name == "并发成员");
    }

    [Fact]
    public async Task LanHost_TaskUpdate_ShouldEnforceStateTransitionsEnumsAndOptimisticLock409()
    {
        using var leaderRepo = new SqliteTodoRepository("Data Source=:memory:");
        using var memberRepo = new SqliteTodoRepository("Data Source=:memory:");
        await leaderRepo.InitializeAsync();
        await memberRepo.InitializeAsync();

        var clock = new MutableTimeProvider(Now);
        var leader = TeamMember.Create("张经理", TeamRole.Leader, Now);
        await leaderRepo.UpsertTeamMemberAsync(leader);

        using var host = new LanTeamSyncHost(leaderRepo, timeProvider: clock);
        await host.StartAsync(port: 0, pairingCode: "334455");
        var hostUrl = $"https://127.0.0.1:{host.BoundPort}";

        using var client = new LanTeamSyncClient(memberRepo, expectedCertificateFingerprint: host.CertificateFingerprint);
        var (joined, _) = await client.JoinAndStartAsync(hostUrl, "334455", "小陈", ["QA"], TimeSpan.FromMinutes(5));

        var archivedTask = TodoItem.Create(
            "已归档任务", Now, assigneeId: joined.MemberId, assigneeName: joined.MemberName,
            assignedById: leader.Id, assignedByName: leader.Name);
        archivedTask.Archive(Now.AddMinutes(1));
        await leaderRepo.AddAsync(archivedTask);

        using var rawHttp = CreatePinnedHttpClient(host.CertificateFingerprint);

        // 1. Illegal state transition Archived -> Completed must return HTTP 400.
        var illegalDto = TeamSyncMapper.ToDto(archivedTask) with { Status = TodoStatus.Completed };
        var illegalJson = JsonSerializer.Serialize(new SyncTaskUpdateRequest(illegalDto), WebJson);
        using (var illegalReq = new HttpRequestMessage(HttpMethod.Post, $"{hostUrl}/api/sync/task-update")
        {
            Content = new StringContent(illegalJson, Encoding.UTF8, "application/json"),
        })
        {
            illegalReq.Headers.Add(TeamSyncMapper.MemberTokenHeader, joined.SessionToken);
            using var illegalResp = await rawHttp.SendAsync(illegalReq);
            Assert.Equal(HttpStatusCode.BadRequest, illegalResp.StatusCode);
        }

        // 2. Undefined enum value must return HTTP 400.
        var badEnumDto = TeamSyncMapper.ToDto(archivedTask) with { Status = (TodoStatus)999 };
        var badEnumJson = JsonSerializer.Serialize(new SyncTaskUpdateRequest(badEnumDto), WebJson);
        using (var badEnumReq = new HttpRequestMessage(HttpMethod.Post, $"{hostUrl}/api/sync/task-update")
        {
            Content = new StringContent(badEnumJson, Encoding.UTF8, "application/json"),
        })
        {
            badEnumReq.Headers.Add(TeamSyncMapper.MemberTokenHeader, joined.SessionToken);
            using var badEnumResp = await rawHttp.SendAsync(badEnumReq);
            Assert.Equal(HttpStatusCode.BadRequest, badEnumResp.StatusCode);
        }

        // 3. Stale ExpectedUpdatedAt must return HTTP 409 Conflict (preventing Lost Update),
        //    and server timestamp must ignore skewed client clock (+1 year ahead).
        var activeTask = TodoItem.Create(
            "并发编辑任务", Now, notes: "v1",
            assigneeId: joined.MemberId, assigneeName: joined.MemberName,
            assignedById: leader.Id, assignedByName: leader.Name);
        await leaderRepo.AddAsync(activeTask);

        var staleDto = TeamSyncMapper.ToDto(activeTask) with
        {
            Notes = "stale write",
            UpdatedAt = Now.AddYears(1), // skewed client clock
        };
        var staleJson = JsonSerializer.Serialize(
            new SyncTaskUpdateRequest(staleDto, ExpectedUpdatedAt: Now.AddMinutes(-5)),
            WebJson);
        using (var staleReq = new HttpRequestMessage(HttpMethod.Post, $"{hostUrl}/api/sync/task-update")
        {
            Content = new StringContent(staleJson, Encoding.UTF8, "application/json"),
        })
        {
            staleReq.Headers.Add(TeamSyncMapper.MemberTokenHeader, joined.SessionToken);
            using var staleResp = await rawHttp.SendAsync(staleReq);
            Assert.Equal(HttpStatusCode.Conflict, staleResp.StatusCode);
        }

        // Valid ExpectedUpdatedAt succeeds and uses server-authoritative clock (NOT Now.AddYears(1)).
        clock.Advance(TimeSpan.FromMinutes(3));
        var validJson = JsonSerializer.Serialize(
            new SyncTaskUpdateRequest(staleDto, ExpectedUpdatedAt: activeTask.UpdatedAt),
            WebJson);
        using (var validReq = new HttpRequestMessage(HttpMethod.Post, $"{hostUrl}/api/sync/task-update")
        {
            Content = new StringContent(validJson, Encoding.UTF8, "application/json"),
        })
        {
            validReq.Headers.Add(TeamSyncMapper.MemberTokenHeader, joined.SessionToken);
            using var validResp = await rawHttp.SendAsync(validReq);
            Assert.Equal(HttpStatusCode.OK, validResp.StatusCode);
        }

        var updatedOnServer = (await leaderRepo.GetByIdAsync(activeTask.Id))!;
        Assert.Equal(clock.GetUtcNow(), updatedOnServer.UpdatedAt);
    }

    [Fact]
    public async Task LanHost_ShouldRateLimitRepeatedPairingFailuresAndSupportChunkedTransfer()
    {
        using var leaderRepo = new SqliteTodoRepository("Data Source=:memory:");
        await leaderRepo.InitializeAsync();
        var clock = new MutableTimeProvider(Now);

        using var host = new LanTeamSyncHost(leaderRepo, timeProvider: clock, maxPairingFailures: 3);
        await host.StartAsync(port: 0, pairingCode: "778899");
        var hostUrl = $"https://127.0.0.1:{host.BoundPort}";

        using var rawHttp = CreatePinnedHttpClient(host.CertificateFingerprint);

        // 1. Repeated wrong pairing codes trigger HTTP 429 lockout and recover after lockout expires.
        for (var i = 0; i < 3; i++)
        {
            using var badReq = new HttpRequestMessage(HttpMethod.Get, $"{hostUrl}/api/health");
            badReq.Headers.Add(TeamSyncMapper.PairingCodeHeader, "000000");
            using var badResp = await rawHttp.SendAsync(badReq);
            Assert.Equal(HttpStatusCode.Unauthorized, badResp.StatusCode);
        }

        using (var lockedReq = new HttpRequestMessage(HttpMethod.Get, $"{hostUrl}/api/health"))
        {
            lockedReq.Headers.Add(TeamSyncMapper.PairingCodeHeader, "778899");
            using var lockedResp = await rawHttp.SendAsync(lockedReq);
            Assert.Equal(HttpStatusCode.TooManyRequests, lockedResp.StatusCode);
        }

        clock.Advance(TimeSpan.FromSeconds(35));
        using (var recoveredReq = new HttpRequestMessage(HttpMethod.Get, $"{hostUrl}/api/health"))
        {
            recoveredReq.Headers.Add(TeamSyncMapper.PairingCodeHeader, "778899");
            using var recoveredResp = await rawHttp.SendAsync(recoveredReq);
            Assert.Equal(HttpStatusCode.OK, recoveredResp.StatusCode);
        }

        // 2. Kestrel natively supports Transfer-Encoding: chunked request bodies.
        var chunkedBody = JsonSerializer.Serialize(
            new SyncJoinRequest("分块成员", ["Kestrel"], "chunked-device-credential-123456"),
            WebJson);
        using var chunkedReq = new HttpRequestMessage(HttpMethod.Post, $"{hostUrl}/api/team/join");
        chunkedReq.Headers.TransferEncodingChunked = true;
        chunkedReq.Headers.Add(TeamSyncMapper.PairingCodeHeader, "778899");
        chunkedReq.Content = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes(chunkedBody)));
        chunkedReq.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        using var chunkedResp = await rawHttp.SendAsync(chunkedReq);
        Assert.Equal(HttpStatusCode.OK, chunkedResp.StatusCode);
    }

    [Fact]
    public async Task LanClient_ShouldPreserveLocalEditOnConflictAndFlushCleanOfflineEdit()
    {
        using var leaderRepo = new SqliteTodoRepository("Data Source=:memory:");
        using var memberRepo = new SqliteTodoRepository("Data Source=:memory:");
        await leaderRepo.InitializeAsync();
        await memberRepo.InitializeAsync();

        var clock = new MutableTimeProvider(Now);
        var leader = TeamMember.Create("张经理", TeamRole.Leader, Now);
        await leaderRepo.UpsertTeamMemberAsync(leader);

        using var host = new LanTeamSyncHost(leaderRepo, timeProvider: clock);
        await host.StartAsync(port: 0, pairingCode: "556677");
        var hostUrl = $"https://127.0.0.1:{host.BoundPort}";

        using var client = new LanTeamSyncClient(memberRepo, expectedCertificateFingerprint: host.CertificateFingerprint);
        var (joined, _) = await client.JoinAndStartAsync(hostUrl, "556677", "林雪", ["Backend"], TimeSpan.FromMinutes(5));

        var task1 = TodoItem.Create(
            "离线编辑任务", Now, notes: "初始",
            assigneeId: joined.MemberId, assigneeName: joined.MemberName,
            assignedById: leader.Id, assignedByName: leader.Name);
        var task2 = TodoItem.Create(
            "双方冲突任务", Now, notes: "初始",
            assigneeId: joined.MemberId, assigneeName: joined.MemberName,
            assignedById: leader.Id, assignedByName: leader.Name);
        await leaderRepo.AddAsync(task1);
        await leaderRepo.AddAsync(task2);
        host.NotifyLocalDataChanged(joined.MemberId);
        await client.PullNowAsync();

        // Case A: Non-conflicting offline local edit flushes cleanly across concurrent PullNowAsync calls.
        var local1 = (await memberRepo.GetByIdAsync(task1.Id))!;
        local1.UpdateDetails(Now.AddMinutes(5), notes: "下属离线提交");
        await memberRepo.UpdateAsync(local1);
        client.MarkLocalChangePending(local1.Id);

        // Case B: Conflicting concurrent edit (both Leader and Subordinate edited task2) triggers SyncConflictDetected without silent overwrite.
        var local2 = (await memberRepo.GetByIdAsync(task2.Id))!;
        local2.UpdateDetails(Now.AddMinutes(6), notes: "下属冲突修改");
        await memberRepo.UpdateAsync(local2);
        client.MarkLocalChangePending(local2.Id);

        var leader2 = (await leaderRepo.GetByIdAsync(task2.Id))!;
        leader2.UpdateDetails(Now.AddMinutes(2), notes: "领导并发修改");
        await leaderRepo.UpdateAsync(leader2);
        host.NotifyLocalDataChanged(joined.MemberId);

        SyncConflictEventArgs? conflict = null;
        client.SyncConflictDetected += (_, e) => conflict = e;

        await Task.WhenAll(client.PullNowAsync(), client.PullNowAsync(), client.PullNowAsync());

        Assert.Equal("下属离线提交", (await leaderRepo.GetByIdAsync(task1.Id))!.Notes);
        Assert.Equal("下属离线提交", (await memberRepo.GetByIdAsync(task1.Id))!.Notes);

        Assert.NotNull(conflict);
        Assert.Equal(task2.Id, conflict.TaskId);
        Assert.Equal("下属冲突修改", (await memberRepo.GetByIdAsync(task2.Id))!.Notes);
        Assert.Equal("领导并发修改", (await leaderRepo.GetByIdAsync(task2.Id))!.Notes);
    }

    private sealed class MutableTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset _utc = initialUtc;

        public void Advance(TimeSpan delta) => _utc += delta;

        public override DateTimeOffset GetUtcNow() => _utc;

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }
}
