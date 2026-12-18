using System.Net;
using System.Net.Security;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TodoAgent.Domain.Abstractions;
using TodoAgent.Domain.Models;
using TodoAgent.Domain.Team;
using TodoAgent.Infrastructure.Persistence;
using TodoAgent.Infrastructure.Sync;

namespace TodoAgent.Tests.Infrastructure;

public sealed class LanTeamSyncTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 6, 0, 0, TimeSpan.Zero);
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private static HttpClient CreatePinnedHttpClient(string expectedSha256Fingerprint) =>
        new(new SocketsHttpHandler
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
        }, disposeHandler: true);

    private static Task<HttpResponseMessage> SendAsync(
        HttpClient http, HttpMethod method, string url, string headerName, string headerValue, object? body = null)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.Add(headerName, headerValue);
        if (body is not null)
        {
            req.Content = new StringContent(JsonSerializer.Serialize(body, WebJson), Encoding.UTF8, "application/json");
        }

        return http.SendAsync(req);
    }

    // Expose only ITodoRepository to exercise hosts without a durable session store.
    public class RepositoryOnly : DispatchProxy
    {
        private ITodoRepository _inner = null!;

        public static ITodoRepository Wrap(ITodoRepository repository)
        {
            var view = Create<ITodoRepository, RepositoryOnly>();
            ((RepositoryOnly)view)._inner = repository;
            return view;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args) => method!.Invoke(_inner, args);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DelegatedUpdate_OnlyChangesMemberEditableFields(bool durableSessions)
    {
        using var leader = new SqliteTodoRepository("Data Source=:memory:");
        using var member = new SqliteTodoRepository("Data Source=:memory:");
        await leader.InitializeAsync();
        await member.InitializeAsync();
        using var host = new LanTeamSyncHost(durableSessions ? leader : RepositoryOnly.Wrap(leader));
        await host.StartAsync(port: 0, pairingCode: "231456");
        using var client = new LanTeamSyncClient(member, expectedCertificateFingerprint: host.CertificateFingerprint);
        var (joined, _) = await client.JoinAndStartAsync(
            $"https://127.0.0.1:{host.BoundPort}", "231456", "小李", [], TimeSpan.FromMinutes(5));

        var task = TodoItem.Create("验收订单", Now, priority: TodoPriority.High,
            assigneeId: joined.MemberId, assigneeName: joined.MemberName,
            assignedById: Guid.NewGuid(), assignedByName: "主管");
        await leader.AddAsync(task);
        if (!durableSessions)
        {
            await host.NotifyLocalDataChangedAsync(joined.MemberId);
        }

        await client.PullNowAsync();
        var local = Assert.Single(await member.ListAllTasksAsync());
        local.UpdateDetails(Now.AddHours(1), title: "改名", notes: "已核对金额",
            priority: TodoPriority.Urgent, dueDate: new DateOnly(2026, 12, 25));
        Assert.True(await client.PushTaskUpdateAsync(local));

        var saved = Assert.Single(await leader.ListAllTasksAsync());
        Assert.Equal("已核对金额", saved.Notes);
        Assert.Equal(task.Title, saved.Title);
        Assert.Equal(task.Priority, saved.Priority);
        Assert.Equal(task.DueDate, saved.DueDate);
        Assert.Equal(task.AssignedById, saved.AssignedById);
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

        using (var wrongPinClient = new LanTeamSyncClient(memberRepo, expectedCertificateFingerprint: new string('0', 64)))
        {
            await Assert.ThrowsAsync<HttpRequestException>(() => wrongPinClient.FetchHealthAsync(hostUrl, "654321"));
        }

        using var client = new LanTeamSyncClient(memberRepo, expectedCertificateFingerprint: host.CertificateFingerprint);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.FetchHealthAsync(hostUrl, "000000"));

        var spoofEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.JoinAndStartAsync(hostUrl, "654321", "张经理", ["架构"]));
        Assert.Contains("冒充领导", spoofEx.Message, StringComparison.Ordinal);

        var joinedEventTcs = new TaskCompletionSource<RemoteMemberJoinedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.RemoteMemberJoined += (_, e) => joinedEventTcs.TrySetResult(e);

        var (joined, _) = await client.JoinAndStartAsync(hostUrl, "654321", "周小雨", ["Avalonia", "UI"], TimeSpan.FromMinutes(5));
        Assert.Equal("周小雨", joined.MemberName);
        Assert.Equal("张经理", joined.LeaderName);
        Assert.False(string.IsNullOrWhiteSpace(joined.SessionToken));
        Assert.Equal("周小雨", (await joinedEventTcs.Task.WaitAsync(TimeSpan.FromSeconds(2))).MemberName);

        var zhouTask = TodoItem.Create("走查 Avalonia 深浅色主题", Now, priority: TodoPriority.High,
            assigneeId: joined.MemberId, assigneeName: joined.MemberName, assignedById: leader.Id, assignedByName: leader.Name);
        var bobTask = TodoItem.Create("压测 SQLite FTS5 查询", Now, priority: TodoPriority.Urgent,
            assigneeId: bob.Id, assigneeName: bob.Name, assignedById: leader.Id, assignedByName: leader.Name);
        await leaderRepo.AddAsync(zhouTask);
        await leaderRepo.AddAsync(bobTask);

        var applied = await client.PullNowAsync();
        Assert.Equal(1, applied.AddedCount);
        Assert.Equal("走查 Avalonia 深浅色主题", Assert.Single(applied.NewlyDelegatedTitles));

        var syncedTask = Assert.Single(await memberRepo.ListAllTasksAsync());
        Assert.Equal(zhouTask.Id, syncedTask.Id);
        Assert.Equal("张经理", syncedTask.AssignedByName);

        var taskEventTcs = new TaskCompletionSource<RemoteTaskUpdatedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.RemoteTaskUpdated += (_, args) => taskEventTcs.TrySetResult(args);

        var nextTask = TodoItem.Create("新增派发", Now, assigneeId: joined.MemberId,
            assigneeName: joined.MemberName, assignedById: leader.Id, assignedByName: leader.Name);
        await leaderRepo.AddAsync(nextTask);

        syncedTask.Complete(Now.AddMinutes(5));
        await memberRepo.UpdateAsync(syncedTask);
        Assert.True(await client.PushTaskUpdateAsync(syncedTask));

        await client.PullNowAsync();
        Assert.NotNull(await memberRepo.GetByIdAsync(nextTask.Id));
        await leaderRepo.DeleteAsync(nextTask.Id);

        Assert.Equal(TodoStatus.Completed, (await leaderRepo.GetByIdAsync(zhouTask.Id))!.Status);
        Assert.Equal("周小雨", (await taskEventTcs.Task.WaitAsync(TimeSpan.FromSeconds(2))).ActorName);

        bobTask.Complete(Now.AddMinutes(6));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.PushTaskUpdateAsync(bobTask));

        using var rawHttp = CreatePinnedHttpClient(host.CertificateFingerprint);
        using var forgedResp = await SendAsync(rawHttp, HttpMethod.Get, $"{hostUrl}/api/sync/snapshot?since=0", TeamSyncMapper.MemberTokenHeader, "forged-token-123");
        Assert.Equal(HttpStatusCode.Unauthorized, forgedResp.StatusCode);

        await leaderRepo.DeleteAsync(zhouTask.Id);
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
        await leaderRepo.UpsertTeamMemberAsync(TeamMember.Create("张经理", TeamRole.Leader, Now));

        using var host = new LanTeamSyncHost(leaderRepo, timeProvider: clock, sessionTtl: TimeSpan.FromHours(2));
        await host.StartAsync(port: 0, pairingCode: "112233");
        var hostUrl = $"https://127.0.0.1:{host.BoundPort}";

        using var legitimateClient = new LanTeamSyncClient(memberRepo, deviceCredential: "legit-device-credential-123456", expectedCertificateFingerprint: host.CertificateFingerprint);
        var (firstJoin, _) = await legitimateClient.JoinAndStartAsync(hostUrl, "112233", "周小雨", ["UI"], TimeSpan.FromMinutes(5));

        using var attackerClient = new LanTeamSyncClient(attackerRepo, deviceCredential: "attacker-device-credential-9999", expectedCertificateFingerprint: host.CertificateFingerprint);
        var hijackEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            attackerClient.JoinAndStartAsync(hostUrl, "112233", "周小雨", ["UI"], TimeSpan.FromMinutes(5)));
        Assert.Contains("绑定其他设备", hijackEx.Message, StringComparison.Ordinal);

        var (secondJoin, _) = await legitimateClient.JoinAndStartAsync(hostUrl, "112233", "周小雨", ["UI", "Avalonia"], TimeSpan.FromMinutes(5));
        Assert.NotEqual(firstJoin.SessionToken, secondJoin.SessionToken);

        using (var rawHttp = CreatePinnedHttpClient(host.CertificateFingerprint))
        using (var oldTokenResp = await SendAsync(rawHttp, HttpMethod.Get, $"{hostUrl}/api/sync/snapshot?since=0", TeamSyncMapper.MemberTokenHeader, firstJoin.SessionToken))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, oldTokenResp.StatusCode);
        }

        await host.StopAsync();
        await host.StartAsync(port: 0, pairingCode: "112233");
        var restartedUrl = $"https://127.0.0.1:{host.BoundPort}";

        using var restartedHttp = CreatePinnedHttpClient(host.CertificateFingerprint);
        using (var validResp = await SendAsync(restartedHttp, HttpMethod.Get, $"{restartedUrl}/api/sync/snapshot?since=0", TeamSyncMapper.MemberTokenHeader, secondJoin.SessionToken))
        {
            Assert.Equal(HttpStatusCode.OK, validResp.StatusCode);
        }

        clock.Advance(TimeSpan.FromHours(3));
        using var expiredResp = await SendAsync(restartedHttp, HttpMethod.Get, $"{restartedUrl}/api/sync/snapshot?since=0", TeamSyncMapper.MemberTokenHeader, secondJoin.SessionToken);
        Assert.Equal(HttpStatusCode.Unauthorized, expiredResp.StatusCode);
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

        using var http = CreatePinnedHttpClient(host.CertificateFingerprint);
        var tasks = Enumerable.Range(0, 8).Select(async i =>
        {
            using var resp = await SendAsync(http, HttpMethod.Post, $"{hostUrl}/api/team/join",
                TeamSyncMapper.PairingCodeHeader, "998877",
                new SyncJoinRequest("并发成员", ["Backend"], $"device-secret-unique-{i:D4}-abcdef"));
            return resp.StatusCode;
        });

        var results = await Task.WhenAll(tasks);
        Assert.Equal(1, results.Count(s => s == HttpStatusCode.OK));
        Assert.Equal(7, results.Count(s => s == HttpStatusCode.Forbidden));
        Assert.Single(await leaderRepo.ListTeamMembersAsync(activeOnly: false), m => m.Name == "并发成员");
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

        var archivedTask = TodoItem.Create("已归档任务", Now, assigneeId: joined.MemberId, assigneeName: joined.MemberName,
            assignedById: leader.Id, assignedByName: leader.Name);
        archivedTask.Archive(Now.AddMinutes(1));
        await leaderRepo.AddAsync(archivedTask);

        using var rawHttp = CreatePinnedHttpClient(host.CertificateFingerprint);
        var updateUrl = $"{hostUrl}/api/sync/task-update";

        using (var illegalResp = await SendAsync(rawHttp, HttpMethod.Post, updateUrl, TeamSyncMapper.MemberTokenHeader, joined.SessionToken,
            new SyncTaskUpdateRequest(TeamSyncMapper.ToDto(archivedTask) with { Status = TodoStatus.Completed })))
        {
            Assert.Equal(HttpStatusCode.BadRequest, illegalResp.StatusCode);
        }

        using (var badEnumResp = await SendAsync(rawHttp, HttpMethod.Post, updateUrl, TeamSyncMapper.MemberTokenHeader, joined.SessionToken,
            new SyncTaskUpdateRequest(TeamSyncMapper.ToDto(archivedTask) with { Status = (TodoStatus)999 })))
        {
            Assert.Equal(HttpStatusCode.BadRequest, badEnumResp.StatusCode);
        }

        var activeTask = TodoItem.Create("并发编辑任务", Now, notes: "initial",
            assigneeId: joined.MemberId, assigneeName: joined.MemberName, assignedById: leader.Id, assignedByName: leader.Name);
        await leaderRepo.AddAsync(activeTask);

        var staleDto = TeamSyncMapper.ToDto(activeTask) with { Notes = "stale write", UpdatedAt = Now.AddYears(1) };
        using (var staleResp = await SendAsync(rawHttp, HttpMethod.Post, updateUrl, TeamSyncMapper.MemberTokenHeader, joined.SessionToken,
            new SyncTaskUpdateRequest(staleDto, ExpectedUpdatedAt: Now.AddMinutes(-5))))
        {
            Assert.Equal(HttpStatusCode.Conflict, staleResp.StatusCode);
        }

        clock.Advance(TimeSpan.FromMinutes(3));
        using (var validResp = await SendAsync(rawHttp, HttpMethod.Post, updateUrl, TeamSyncMapper.MemberTokenHeader, joined.SessionToken,
            new SyncTaskUpdateRequest(staleDto, ExpectedUpdatedAt: activeTask.UpdatedAt)))
        {
            Assert.Equal(HttpStatusCode.OK, validResp.StatusCode);
        }

        Assert.Equal(clock.GetUtcNow(), (await leaderRepo.GetByIdAsync(activeTask.Id))!.UpdatedAt);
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
        for (var i = 0; i < 3; i++)
        {
            using var badResp = await SendAsync(rawHttp, HttpMethod.Get, $"{hostUrl}/api/health", TeamSyncMapper.PairingCodeHeader, "000000");
            Assert.Equal(HttpStatusCode.Unauthorized, badResp.StatusCode);
        }

        using (var lockedResp = await SendAsync(rawHttp, HttpMethod.Get, $"{hostUrl}/api/health", TeamSyncMapper.PairingCodeHeader, "778899"))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, lockedResp.StatusCode);
        }

        clock.Advance(TimeSpan.FromSeconds(35));
        using (var recoveredResp = await SendAsync(rawHttp, HttpMethod.Get, $"{hostUrl}/api/health", TeamSyncMapper.PairingCodeHeader, "778899"))
        {
            Assert.Equal(HttpStatusCode.OK, recoveredResp.StatusCode);
        }

        var chunkedBody = JsonSerializer.Serialize(new SyncJoinRequest("分块成员", ["Kestrel"], "chunked-device-credential-123456"), WebJson);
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

        var task1 = TodoItem.Create("离线编辑任务", Now, notes: "初始",
            assigneeId: joined.MemberId, assigneeName: joined.MemberName, assignedById: leader.Id, assignedByName: leader.Name);
        var task2 = TodoItem.Create("双方冲突任务", Now, notes: "初始",
            assigneeId: joined.MemberId, assigneeName: joined.MemberName, assignedById: leader.Id, assignedByName: leader.Name);
        await leaderRepo.AddAsync(task1);
        await leaderRepo.AddAsync(task2);
        await client.PullNowAsync();

        var local1 = (await memberRepo.GetByIdAsync(task1.Id))!;
        local1.UpdateDetails(Now.AddMinutes(5), notes: "下属离线提交");
        await memberRepo.UpdateAsync(local1);
        client.MarkLocalChangePending(local1.Id);

        var local2 = (await memberRepo.GetByIdAsync(task2.Id))!;
        local2.UpdateDetails(Now.AddMinutes(6), notes: "下属冲突修改");
        await memberRepo.UpdateAsync(local2);
        client.MarkLocalChangePending(local2.Id);

        var leader2 = (await leaderRepo.GetByIdAsync(task2.Id))!;
        leader2.UpdateDetails(Now.AddMinutes(2), notes: "领导并发修改");
        await leaderRepo.UpdateAsync(leader2);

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

    [Fact]
    public async Task ConcurrentUpdates_WithSameVersion_RejectOneAndPersistRevision()
    {
        using var db = new TestDatabase();
        using var repo = db.Open();
        await repo.InitializeAsync();
        var now = DateTimeOffset.UtcNow;

        var leader = TeamMember.Create("Leader", TeamRole.Leader, now);
        await repo.UpsertTeamMemberAsync(leader);

        string token;
        long revisionBeforeRestart;

        await using (var host1 = new LanTeamSyncHost(repo))
        {
            await host1.StartAsync(0, "123456");
            using var http = CreatePinnedHttpClient(host1.CertificateFingerprint);
            var baseUrl = $"https://127.0.0.1:{host1.BoundPort}";

            using var joinResp = await SendAsync(http, HttpMethod.Post, $"{baseUrl}/api/team/join",
                TeamSyncMapper.PairingCodeHeader, "123456",
                new SyncJoinRequest("Alice", ["backend"], "device-secret-1234567890"));
            Assert.Equal(HttpStatusCode.OK, joinResp.StatusCode);
            var joined = JsonSerializer.Deserialize<SyncJoinResponse>(await joinResp.Content.ReadAsStringAsync(), WebJson)!;
            token = joined.SessionToken;

            var delegatedTask = TodoItem.Create("Concurrent Task", now, notes: "initial",
                assigneeId: joined.MemberId, assigneeName: joined.MemberName, assignedById: leader.Id, assignedByName: leader.Name);
            await repo.AddAsync(delegatedTask);

            Task<HttpResponseMessage> SendUpdate(string note)
            {
                var clone = delegatedTask.Clone();
                clone.UpdateDetails(now.AddSeconds(1), notes: note);
                return SendAsync(http, HttpMethod.Post, $"{baseUrl}/api/sync/task-update",
                    TeamSyncMapper.MemberTokenHeader, token,
                    new SyncTaskUpdateRequest(TeamSyncMapper.ToDto(clone), ExpectedUpdatedAt: delegatedTask.UpdatedAt));
            }

            var responses = await Task.WhenAll(SendUpdate("edit-A"), SendUpdate("edit-B"));
            Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Conflict], responses.Select(r => r.StatusCode).OrderBy(s => (int)s).ToArray());

            var okBody = JsonSerializer.Deserialize<SyncTaskUpdateResponse>(
                await responses.First(r => r.StatusCode == HttpStatusCode.OK).Content.ReadAsStringAsync(), WebJson)!;
            revisionBeforeRestart = okBody.Revision;
            Assert.True(revisionBeforeRestart >= 2);
            await host1.StopAsync();
        }

        await using var host2 = new LanTeamSyncHost(repo);
        await host2.StartAsync(0, "123456");
        using var http2 = CreatePinnedHttpClient(host2.CertificateFingerprint);
        using var snapResp = await SendAsync(http2, HttpMethod.Get, $"https://127.0.0.1:{host2.BoundPort}/api/sync/snapshot?since=0",
            TeamSyncMapper.MemberTokenHeader, token);
        Assert.Equal(HttpStatusCode.OK, snapResp.StatusCode);
        var snap = JsonSerializer.Deserialize<SyncSnapshotResponse>(await snapResp.Content.ReadAsStringAsync(), WebJson)!;
        Assert.True(snap.Revision >= revisionBeforeRestart);
        await host2.StopAsync();
    }

    [Fact]
    public async Task LanTeamSyncHost_PersistedTlsCert_PreservesFingerprintAcrossRestarts()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"todoagent-cert-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var certPath = Path.Combine(tempDir, "lan-sync-cert.pfx");
        var dbPath = Path.Combine(tempDir, "leader.db");

        try
        {
            using var repo = new SqliteTodoRepository(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Pooling = false,
            }.ToString());
            await repo.InitializeAsync();
            await repo.UpsertTeamMemberAsync(TeamMember.Create("Leader", TeamRole.Leader, DateTimeOffset.UtcNow));

            string firstFingerprint;
            await using (var host1 = new LanTeamSyncHost(repo, certificatePath: certPath))
            {
                await host1.StartAsync(0, "123456");
                firstFingerprint = host1.CertificateFingerprint;
                Assert.True(TodoAgent.Infrastructure.Settings.LocalSecretProtector.IsProtectedValue(await File.ReadAllTextAsync(certPath)));
                Assert.Equal(64, firstFingerprint.Length);
                await host1.StopAsync();
            }

            await using var host2 = new LanTeamSyncHost(repo, certificatePath: certPath);
            await host2.StartAsync(0, "123456");
            Assert.Equal(firstFingerprint, host2.CertificateFingerprint);
            await host2.StopAsync();
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private sealed class MutableTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset _utc = initialUtc;
        public void Advance(TimeSpan delta) => _utc += delta;
        public override DateTimeOffset GetUtcNow() => _utc;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }
}
