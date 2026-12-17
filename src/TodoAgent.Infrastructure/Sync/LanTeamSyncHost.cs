using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Serilog;
using TodoAgent.Domain.Abstractions;
using TodoAgent.Domain.Models;
using TodoAgent.Domain.Team;
using TodoAgent.Domain.Validation;

namespace TodoAgent.Infrastructure.Sync;

/// <summary>
/// Embedded zero-admin HTTP/1.1 JSON sync host built on <see cref="TcpListener"/>.
/// Enforces strict credential separation, device-credential binding, pairing-code rate limiting,
/// async request timeouts, bounded concurrency, and domain state-machine validation.
/// </summary>
public sealed class LanTeamSyncHost : IDisposable
{
    private const int MaxRequestBytes = 2 * 1024 * 1024;
    private const int MinDeviceCredentialLength = 16;
    private const int DefaultMaxConcurrentConnections = 32;
    private const int DefaultMaxPairingFailures = 5;
    private static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan PairingFailureWindow = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan BasePairingLockout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaxPairingLockout = TimeSpan.FromMinutes(10);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly ITodoRepository _repository;
    private readonly ITeamSyncSessionStore? _sessionStore;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger? _logger;
    private readonly TimeSpan _requestTimeout;
    private readonly int _maxPairingFailures;
    private readonly SemaphoreSlim _connectionGate;
    private readonly object _sync = new();

    // Fallback in-memory session storage when repository does not implement ITeamSyncSessionStore.
    private readonly ConcurrentDictionary<Guid, TeamSyncSessionRecord> _fallbackSessionsByMember = new();
    private readonly ConcurrentDictionary<string, PairingAttemptState> _pairingAttemptsByIp = new(StringComparer.Ordinal);

    private TcpListener? _listener;
    private CancellationTokenSource? _loopCts;
    private Task? _acceptLoop;
    private long _revision = 1;
    private string _pairingCode = string.Empty;

    public LanTeamSyncHost(
        ITodoRepository repository,
        TimeProvider? timeProvider = null,
        ILogger? logger = null,
        ITeamSyncSessionStore? sessionStore = null,
        TimeSpan? requestTimeout = null,
        int maxConcurrentConnections = DefaultMaxConcurrentConnections,
        int maxPairingFailures = DefaultMaxPairingFailures)
    {
        ArgumentNullException.ThrowIfNull(repository);
        _repository = repository;
        _sessionStore = sessionStore ?? repository as ITeamSyncSessionStore;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger;
        _requestTimeout = requestTimeout is { } t && t > TimeSpan.Zero ? t : DefaultRequestTimeout;
        _maxPairingFailures = Math.Max(1, maxPairingFailures);
        _connectionGate = new SemaphoreSlim(Math.Max(1, maxConcurrentConnections), Math.Max(1, maxConcurrentConnections));
    }

    public event EventHandler<RemoteTaskUpdatedEventArgs>? RemoteTaskUpdated;

    public event EventHandler<RemoteMemberJoinedEventArgs>? RemoteMemberJoined;

    public bool IsRunning { get; private set; }

    public int BoundPort { get; private set; }

    public string PairingCode => _pairingCode;

    public long CurrentRevision => Interlocked.Read(ref _revision);

    public IReadOnlyList<string> AccessibleUrls => IsRunning ? LanNetworkHelper.GetBindableUrls(BoundPort) : [];

    public void Start(int port, string pairingCode)
    {
        if (string.IsNullOrWhiteSpace(pairingCode))
        {
            throw new ArgumentException("Pairing code cannot be empty.", nameof(pairingCode));
        }

        lock (_sync)
        {
            if (IsRunning)
            {
                return;
            }

            _pairingCode = pairingCode.Trim();
            _pairingAttemptsByIp.Clear();
            _listener = new TcpListener(IPAddress.Any, port);
            _listener.Start();
            BoundPort = ((IPEndPoint)_listener.LocalEndpoint).Port;

            _loopCts = new CancellationTokenSource();
            IsRunning = true;
            var listener = _listener;
            var token = _loopCts.Token;
            _acceptLoop = Task.Run(() => AcceptLoopAsync(listener, token));
        }

        _logger?.Information("LAN Team Sync Host started on port {Port}", BoundPort);
    }

    public void Stop()
    {
        TcpListener? listener;
        CancellationTokenSource? cts;

        lock (_sync)
        {
            if (!IsRunning)
            {
                return;
            }

            IsRunning = false;
            listener = _listener;
            cts = _loopCts;
            _listener = null;
            _loopCts = null;
        }

        cts?.Cancel();
        try
        {
            listener?.Stop();
        }
        catch (SocketException)
        {
            // Ignore shutdown socket errors.
        }

        cts?.Dispose();
        _logger?.Information("LAN Team Sync Host stopped.");
    }

    public long NotifyLocalDataChanged() => Interlocked.Increment(ref _revision);

    /// <summary>
    /// Allows the Leader to explicitly unbind a subordinate's device credential (e.g. after hardware replacement).
    /// </summary>
    public async Task RevokeMemberDeviceBindingAsync(Guid memberId, CancellationToken cancellationToken = default)
    {
        if (memberId == Guid.Empty)
        {
            return;
        }

        if (_sessionStore is not null)
        {
            await _sessionStore.DeleteSessionByMemberIdAsync(memberId, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            _fallbackSessionsByMember.TryRemove(memberId, out _);
        }
    }

    public void Dispose()
    {
        Stop();
        _connectionGate.Dispose();
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                break;
            }

            if (!_connectionGate.Wait(0))
            {
                // Bounded concurrency guard: drop excess connections cleanly without unbounded task growth.
                try
                {
                    await using var stream = client.GetStream();
                    using var busyCts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                    await WriteJsonResponseAsync(
                        stream,
                        503,
                        "Service Unavailable",
                        new { error = "主机当前连接数已达上限，请稍后重试。" },
                        busyCts.Token).ConfigureAwait(false);
                }
                catch
                {
                    // Ignore write errors while shedding load.
                }
                finally
                {
                    client.Dispose();
                }

                continue;
            }

            _ = Task.Run(() => HandleClientWithGateReleaseAsync(client, cancellationToken), CancellationToken.None);
        }
    }

    private async Task HandleClientWithGateReleaseAsync(TcpClient client, CancellationToken cancellationToken)
    {
        try
        {
            await HandleClientAsync(client, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                _connectionGate.Release();
            }
            catch (ObjectDisposedException)
            {
                // Host disposed during shutdown.
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken cancellationToken)
    {
        using (client)
        {
            var remoteIp = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "unknown";
            using var requestCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            requestCts.CancelAfter(_requestTimeout);
            var reqToken = requestCts.Token;

            try
            {
                await using var stream = client.GetStream();
                var request = await ReadHttpRequestAsync(stream, reqToken).ConfigureAwait(false);
                if (request is null)
                {
                    return;
                }

                await RouteRequestAsync(stream, request, remoteIp, reqToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
            {
                // Client disconnected normally or async request timeout elapsed.
            }
            catch (Exception ex)
            {
                _logger?.Warning(ex, "Unhandled error while serving LAN sync request");
            }
        }
    }

    private async Task RouteRequestAsync(
        NetworkStream stream,
        ParsedHttpRequest req,
        string remoteIp,
        CancellationToken cancellationToken)
    {
        // 1. Pairing-code gated endpoints: health & subordinate device-bound registration.
        if (req.Method == "GET" && req.Path.Equals("/api/health", StringComparison.OrdinalIgnoreCase))
        {
            var authOutcome = ValidatePairingCodeWithRateLimit(req.Headers, remoteIp);
            if (authOutcome == PairingCheckResult.LockedOut)
            {
                await WriteJsonResponseAsync(
                    stream,
                    429,
                    "Too Many Requests",
                    new { error = "配对码错误次数过多，已触发临时限流，请稍后再试。" },
                    cancellationToken).ConfigureAwait(false);
                return;
            }

            if (authOutcome != PairingCheckResult.Valid)
            {
                await WriteUnauthorizedAsync(stream, "配对码无效，请核对领导端显示的 6 位配对码。", cancellationToken).ConfigureAwait(false);
                return;
            }

            var members = await _repository.ListTeamMembersAsync(activeOnly: true, cancellationToken).ConfigureAwait(false);
            var leader = members.FirstOrDefault(m => m.IsLeader)?.Name ?? "领导端";
            var info = new SyncServerInfo(leader, members.Count, CurrentRevision, "2.1");
            await WriteJsonResponseAsync(stream, 200, "OK", info, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (req.Method == "POST" && req.Path.Equals("/api/team/join", StringComparison.OrdinalIgnoreCase))
        {
            var authOutcome = ValidatePairingCodeWithRateLimit(req.Headers, remoteIp);
            if (authOutcome == PairingCheckResult.LockedOut)
            {
                await WriteJsonResponseAsync(
                    stream,
                    429,
                    "Too Many Requests",
                    new { error = "配对码错误次数过多，已触发临时限流，请稍后再试。" },
                    cancellationToken).ConfigureAwait(false);
                return;
            }

            if (authOutcome != PairingCheckResult.Valid)
            {
                await WriteUnauthorizedAsync(stream, "配对码无效，无法加入团队。", cancellationToken).ConfigureAwait(false);
                return;
            }

            SyncJoinRequest? joinReq;
            try
            {
                joinReq = JsonSerializer.Deserialize<SyncJoinRequest>(req.Body, JsonOptions);
            }
            catch (JsonException)
            {
                await WriteJsonResponseAsync(stream, 400, "Bad Request", new { error = "Invalid JSON payload." }, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            if (joinReq is null || string.IsNullOrWhiteSpace(joinReq.MemberName))
            {
                await WriteJsonResponseAsync(stream, 400, "Bad Request", new { error = "请填写你的姓名后再加入团队。" }, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            if (string.IsNullOrWhiteSpace(joinReq.DeviceCredential)
                || joinReq.DeviceCredential.Trim().Length < MinDeviceCredentialLength)
            {
                await WriteJsonResponseAsync(
                    stream,
                    400,
                    "Bad Request",
                    new { error = "缺少有效的设备绑定凭证，无法加入团队。" },
                    cancellationToken).ConfigureAwait(false);
                return;
            }

            var requestedName = joinReq.MemberName.Trim();
            var deviceHash = TeamSyncMapper.ComputeCredentialHash(joinReq.DeviceCredential);
            var members = await _repository.ListTeamMembersAsync(activeOnly: false, cancellationToken).ConfigureAwait(false);
            var existing = members.FirstOrDefault(m => string.Equals(m.Name, requestedName, StringComparison.OrdinalIgnoreCase));

            // Critical security boundary: external clients can NEVER join or impersonate a Leader via pairing code.
            if (existing is { IsLeader: true })
            {
                await WriteJsonResponseAsync(
                    stream,
                    403,
                    "Forbidden",
                    new { error = "该姓名为团队领导账号，外部设备不可通过下属配对码冒充领导身份。" },
                    cancellationToken).ConfigureAwait(false);
                return;
            }

            // Anti-takeover boundary: if this subordinate name is already bound to another device, reject takeover.
            if (existing is not null)
            {
                var existingBinding = await GetSessionByMemberIdAsync(existing.Id, cancellationToken).ConfigureAwait(false);
                if (existingBinding is not null
                    && !FixedTimeEqualsAscii(existingBinding.DeviceCredentialHash, deviceHash))
                {
                    await WriteJsonResponseAsync(
                        stream,
                        403,
                        "Forbidden",
                        new { error = "该成员身份已绑定其他设备，禁止同名接管；如需更换设备，请由领导端重置绑定。" },
                        cancellationToken).ConfigureAwait(false);
                    return;
                }
            }

            TeamMember member;
            try
            {
                if (existing is not null)
                {
                    var skills = joinReq.Skills is { Count: > 0 } ? joinReq.Skills : existing.Skills;
                    existing.UpdateProfile(existing.Name, TeamRole.Member, skills, isActive: true);
                    member = existing;
                }
                else
                {
                    member = TeamMember.Create(requestedName, TeamRole.Member, _timeProvider.GetUtcNow(), joinReq.Skills);
                }

                await _repository.UpsertTeamMemberAsync(member, cancellationToken).ConfigureAwait(false);
            }
            catch (DomainException ex)
            {
                await WriteJsonResponseAsync(stream, 400, "Bad Request", new { error = ex.Message }, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            // Issue fresh 256-bit session token and overwrite previous session hash for this member (invalidating old sessions).
            var sessionToken = LeaderPasscodeHasher.GenerateSessionToken();
            var sessionTokenHash = TeamSyncMapper.ComputeCredentialHash(sessionToken);
            var sessionRecord = new TeamSyncSessionRecord(
                member.Id,
                deviceHash,
                sessionTokenHash,
                _timeProvider.GetUtcNow());
            await UpsertSessionAsync(sessionRecord, cancellationToken).ConfigureAwait(false);

            var nextRev = NotifyLocalDataChanged();
            var leaderName = members.FirstOrDefault(m => m.IsLeader)?.Name ?? "领导";
            RemoteMemberJoined?.Invoke(this, new RemoteMemberJoinedEventArgs(member.Id, member.Name));

            await WriteJsonResponseAsync(
                stream,
                200,
                "OK",
                new SyncJoinResponse(member.Id, member.Name, sessionToken, leaderName, nextRev),
                cancellationToken).ConfigureAwait(false);
            return;
        }

        // 2. Member-token gated endpoints: caller identity comes EXCLUSIVELY from persisted server-issued session token.
        var authenticatedMember = await AuthenticateMemberTokenAsync(req.Headers, cancellationToken).ConfigureAwait(false);
        if (authenticatedMember is null)
        {
            await WriteUnauthorizedAsync(stream, "成员会话凭证无效或已过期，请重新加入团队。", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (req.Method == "GET" && req.Path.Equals("/api/sync/snapshot", StringComparison.OrdinalIgnoreCase))
        {
            var currentRev = CurrentRevision;
            if (req.Query.TryGetValue("since", out var sinceText)
                && long.TryParse(sinceText, out var sinceRev)
                && sinceRev == currentRev)
            {
                var unchanged = new SyncSnapshotResponse(currentRev, Unchanged: true, [], []);
                await WriteJsonResponseAsync(stream, 200, "OK", unchanged, cancellationToken).ConfigureAwait(false);
                return;
            }

            var members = await _repository.ListTeamMembersAsync(activeOnly: true, cancellationToken).ConfigureAwait(false);
            var allTasks = await _repository.ListAllTasksAsync(cancellationToken).ConfigureAwait(false);

            // Strictly scope to tasks assigned to the authenticated subordinate only.
            var scopedTasks = allTasks.Where(t => t.AssigneeId == authenticatedMember.Id).ToList();

            var snapshot = new SyncSnapshotResponse(
                Revision: currentRev,
                Unchanged: false,
                Members: members.Select(TeamSyncMapper.ToDto).ToList(),
                Tasks: scopedTasks.Select(TeamSyncMapper.ToDto).ToList());

            await WriteJsonResponseAsync(stream, 200, "OK", snapshot, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (req.Method == "POST" && req.Path.Equals("/api/sync/task-update", StringComparison.OrdinalIgnoreCase))
        {
            SyncTaskUpdateRequest? updateReq;
            try
            {
                updateReq = JsonSerializer.Deserialize<SyncTaskUpdateRequest>(req.Body, JsonOptions);
            }
            catch (JsonException)
            {
                await WriteJsonResponseAsync(stream, 400, "Bad Request", new { error = "Invalid JSON payload." }, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            if (updateReq?.Task is null)
            {
                await WriteJsonResponseAsync(stream, 400, "Bad Request", new { error = "Missing task payload." }, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            if (!Enum.IsDefined(updateReq.Task.Status))
            {
                await WriteJsonResponseAsync(
                    stream,
                    400,
                    "Bad Request",
                    new { error = $"非法的任务状态值：{(int)updateReq.Task.Status}。" },
                    cancellationToken).ConfigureAwait(false);
                return;
            }

            if (!Enum.IsDefined(updateReq.Task.Priority))
            {
                await WriteJsonResponseAsync(
                    stream,
                    400,
                    "Bad Request",
                    new { error = $"非法的任务优先级值：{(int)updateReq.Task.Priority}。" },
                    cancellationToken).ConfigureAwait(false);
                return;
            }

            TodoItem incoming;
            try
            {
                incoming = TeamSyncMapper.FromDto(updateReq.Task);
            }
            catch (DomainException ex)
            {
                await WriteJsonResponseAsync(stream, 400, "Bad Request", new { error = ex.Message }, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            var existing = await _repository.GetByIdAsync(incoming.Id, cancellationToken).ConfigureAwait(false);
            var serverNow = _timeProvider.GetUtcNow();

            try
            {
                if (existing is null)
                {
                    if (!TodoItem.CanTransition(TodoStatus.Pending, incoming.Status))
                    {
                        throw new DomainException(
                            "INVALID_STATUS_TRANSITION",
                            $"Cannot create task directly in status {incoming.Status}.");
                    }

                    var effectiveUpdatedAt = incoming.UpdatedAt > serverNow ? incoming.UpdatedAt : serverNow;

                    // Subordinate may only create personal tasks assigned to themselves (never impersonating delegation).
                    var personalTask = TodoItem.Rehydrate(
                        incoming.Id,
                        incoming.Title,
                        incoming.Notes,
                        incoming.Status,
                        incoming.Priority,
                        incoming.DueDate,
                        incoming.Tags,
                        incoming.SubTasks,
                        incoming.CreatedAt,
                        effectiveUpdatedAt,
                        incoming.Status == TodoStatus.Completed ? serverNow : null,
                        authenticatedMember.Id,
                        authenticatedMember.Name,
                        assignedById: null,
                        assignedByName: null);

                    await _repository.UpsertSnapshotAsync(personalTask, cancellationToken).ConfigureAwait(false);
                    incoming = personalTask;
                }
                else
                {
                    if (existing.AssigneeId != authenticatedMember.Id)
                    {
                        await WriteJsonResponseAsync(stream, 403, "Forbidden", new { error = "只能更新指派给自己的任务。" }, cancellationToken)
                            .ConfigureAwait(false);
                        return;
                    }

                    if (!existing.CanTransitionTo(incoming.Status))
                    {
                        throw new DomainException(
                            "INVALID_STATUS_TRANSITION",
                            $"Cannot transition task from {existing.Status} to {incoming.Status}.");
                    }

                    var effectiveUpdatedAt = serverNow;
                    if (incoming.UpdatedAt > effectiveUpdatedAt)
                    {
                        effectiveUpdatedAt = incoming.UpdatedAt;
                    }

                    if (effectiveUpdatedAt <= existing.UpdatedAt)
                    {
                        effectiveUpdatedAt = existing.UpdatedAt.AddTicks(1);
                    }

                    var completedAt = incoming.Status switch
                    {
                        TodoStatus.Completed => existing.Status == TodoStatus.Completed
                            ? (existing.CompletedAt ?? serverNow)
                            : serverNow,
                        TodoStatus.Pending or TodoStatus.InProgress => null,
                        _ => existing.CompletedAt,
                    };

                    // Protect Leader-delegated metadata from subordinate tampering.
                    var sanitized = TodoItem.Rehydrate(
                        existing.Id,
                        existing.IsDelegated ? existing.Title : incoming.Title,
                        incoming.Notes,
                        incoming.Status,
                        existing.IsDelegated ? existing.Priority : incoming.Priority,
                        existing.IsDelegated ? existing.DueDate : incoming.DueDate,
                        incoming.Tags,
                        incoming.SubTasks,
                        existing.CreatedAt,
                        effectiveUpdatedAt,
                        completedAt,
                        existing.AssigneeId,
                        existing.AssigneeName,
                        existing.AssignedById,
                        existing.AssignedByName);

                    await _repository.UpsertSnapshotAsync(sanitized, cancellationToken).ConfigureAwait(false);
                    incoming = sanitized;
                }
            }
            catch (DomainException ex)
            {
                await WriteJsonResponseAsync(stream, 400, "Bad Request", new { error = ex.Message }, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            var nextRev = NotifyLocalDataChanged();
            RemoteTaskUpdated?.Invoke(
                this,
                new RemoteTaskUpdatedEventArgs(
                    authenticatedMember.Id,
                    authenticatedMember.Name,
                    incoming.Id,
                    incoming.Title,
                    incoming.Status));

            await WriteJsonResponseAsync(
                stream,
                200,
                "OK",
                new SyncTaskUpdateResponse(true, nextRev, "已同步到领导端", incoming.UpdatedAt),
                cancellationToken).ConfigureAwait(false);
            return;
        }

        await WriteJsonResponseAsync(stream, 404, "Not Found", new { error = "Endpoint not found." }, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<TeamMember?> AuthenticateMemberTokenAsync(
        Dictionary<string, string> headers,
        CancellationToken cancellationToken)
    {
        if (!headers.TryGetValue(TeamSyncMapper.MemberTokenHeader, out var token) || string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        var tokenHash = TeamSyncMapper.ComputeCredentialHash(token);
        var session = await GetSessionByTokenHashAsync(tokenHash, cancellationToken).ConfigureAwait(false);
        if (session is null)
        {
            return null;
        }

        var member = await _repository.GetTeamMemberByIdAsync(session.MemberId, cancellationToken).ConfigureAwait(false);
        return member is { IsActive: true, IsLeader: false } ? member : null;
    }

    private Task<TeamSyncSessionRecord?> GetSessionByMemberIdAsync(Guid memberId, CancellationToken cancellationToken)
    {
        if (_sessionStore is not null)
        {
            return _sessionStore.GetSessionByMemberIdAsync(memberId, cancellationToken);
        }

        return Task.FromResult(_fallbackSessionsByMember.TryGetValue(memberId, out var session) ? session : null);
    }

    private Task<TeamSyncSessionRecord?> GetSessionByTokenHashAsync(string tokenHash, CancellationToken cancellationToken)
    {
        if (_sessionStore is not null)
        {
            return _sessionStore.GetSessionByTokenHashAsync(tokenHash, cancellationToken);
        }

        var match = _fallbackSessionsByMember.Values.FirstOrDefault(s =>
            FixedTimeEqualsAscii(s.SessionTokenHash, tokenHash));
        return Task.FromResult(match);
    }

    private Task UpsertSessionAsync(TeamSyncSessionRecord session, CancellationToken cancellationToken)
    {
        if (_sessionStore is not null)
        {
            return _sessionStore.UpsertSessionAsync(session, cancellationToken);
        }

        _fallbackSessionsByMember[session.MemberId] = session;
        return Task.CompletedTask;
    }

    private PairingCheckResult ValidatePairingCodeWithRateLimit(Dictionary<string, string> headers, string remoteIp)
    {
        var now = _timeProvider.GetUtcNow();
        var state = _pairingAttemptsByIp.GetOrAdd(remoteIp, _ => new PairingAttemptState());

        lock (state)
        {
            if (state.LockedUntilUtc > now)
            {
                return PairingCheckResult.LockedOut;
            }

            if (IsPairingCodeValid(headers))
            {
                state.FailureCount = 0;
                state.LockedUntilUtc = DateTimeOffset.MinValue;
                state.LastFailureUtc = DateTimeOffset.MinValue;
                return PairingCheckResult.Valid;
            }

            if (state.LastFailureUtc != DateTimeOffset.MinValue && now - state.LastFailureUtc > PairingFailureWindow)
            {
                state.FailureCount = 0;
            }

            state.FailureCount++;
            state.LastFailureUtc = now;

            if (state.FailureCount >= _maxPairingFailures)
            {
                var exponent = Math.Min(state.FailureCount - _maxPairingFailures, 5);
                var lockoutSeconds = Math.Min(
                    BasePairingLockout.TotalSeconds * Math.Pow(2, exponent),
                    MaxPairingLockout.TotalSeconds);
                state.LockedUntilUtc = now.AddSeconds(lockoutSeconds);
            }

            return PairingCheckResult.Invalid;
        }
    }

    private bool IsPairingCodeValid(Dictionary<string, string> headers)
    {
        if (!headers.TryGetValue(TeamSyncMapper.PairingCodeHeader, out var provided) || string.IsNullOrEmpty(provided))
        {
            return false;
        }

        return FixedTimeEqualsAscii(_pairingCode, provided.Trim());
    }

    private static bool FixedTimeEqualsAscii(string expected, string actual)
    {
        var expectedBytes = Encoding.UTF8.GetBytes(expected);
        var actualBytes = Encoding.UTF8.GetBytes(actual);
        return expectedBytes.Length == actualBytes.Length
               && CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes);
    }

    private static Task WriteUnauthorizedAsync(NetworkStream stream, string message, CancellationToken cancellationToken) =>
        WriteJsonResponseAsync(stream, 401, "Unauthorized", new { error = message }, cancellationToken);

    private static async Task<ParsedHttpRequest?> ReadHttpRequestAsync(
        NetworkStream stream,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[4096];
        using var headerMs = new MemoryStream();
        var headerEndIndex = -1;

        while (headerEndIndex < 0)
        {
            var bytesRead = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (bytesRead == 0)
            {
                return null;
            }

            headerMs.Write(buffer, 0, bytesRead);
            if (headerMs.Length > 32 * 1024)
            {
                return null;
            }

            headerEndIndex = FindHeaderDelimiter(headerMs.GetBuffer(), (int)headerMs.Length);
        }

        var allBytes = headerMs.GetBuffer();
        var totalBuffered = (int)headerMs.Length;
        var headerText = Encoding.ASCII.GetString(allBytes, 0, headerEndIndex);
        var lines = headerText.Split("\r\n", StringSplitOptions.None);
        if (lines.Length == 0)
        {
            return null;
        }

        var requestLineParts = lines[0].Split(' ', 3);
        if (requestLineParts.Length < 2)
        {
            return null;
        }

        var method = requestLineParts[0].ToUpperInvariant();
        var rawTarget = requestLineParts[1];
        var (path, query) = ParseTarget(rawTarget);

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 1; i < lines.Length; i++)
        {
            var colon = lines[i].IndexOf(':');
            if (colon > 0)
            {
                headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
            }
        }

        var contentLength = 0;
        if (headers.TryGetValue("Content-Length", out var lenText))
        {
            if (!int.TryParse(lenText, out contentLength))
            {
                return null;
            }
        }

        if (contentLength < 0 || contentLength > MaxRequestBytes)
        {
            return null;
        }

        var bodyStart = headerEndIndex + 4;
        var alreadyReadBody = Math.Max(0, totalBuffered - bodyStart);
        var bodyBytes = new byte[contentLength];

        if (alreadyReadBody > 0 && contentLength > 0)
        {
            var toCopy = Math.Min(alreadyReadBody, contentLength);
            Buffer.BlockCopy(allBytes, bodyStart, bodyBytes, 0, toCopy);
        }

        var offset = Math.Min(alreadyReadBody, contentLength);
        while (offset < contentLength)
        {
            var read = await stream.ReadAsync(bodyBytes.AsMemory(offset, contentLength - offset), cancellationToken)
                .ConfigureAwait(false);
            if (read == 0)
            {
                // Reject truncated HTTP bodies when the peer disconnects before sending Content-Length bytes.
                return null;
            }

            offset += read;
        }

        var body = contentLength > 0 ? Encoding.UTF8.GetString(bodyBytes, 0, offset) : string.Empty;
        return new ParsedHttpRequest(method, path, query, headers, body);
    }

    private static int FindHeaderDelimiter(byte[] data, int length)
    {
        for (var i = 0; i <= length - 4; i++)
        {
            if (data[i] == '\r' && data[i + 1] == '\n' && data[i + 2] == '\r' && data[i + 3] == '\n')
            {
                return i;
            }
        }

        return -1;
    }

    private static (string Path, Dictionary<string, string> Query) ParseTarget(string rawTarget)
    {
        var query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var qIndex = rawTarget.IndexOf('?');
        if (qIndex < 0)
        {
            return (rawTarget, query);
        }

        var path = rawTarget[..qIndex];
        var queryString = rawTarget[(qIndex + 1)..];
        foreach (var pair in queryString.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            if (eq > 0)
            {
                var key = Uri.UnescapeDataString(pair[..eq]);
                var val = Uri.UnescapeDataString(pair[(eq + 1)..]);
                query[key] = val;
            }
        }

        return (path, query);
    }

    private static async Task WriteJsonResponseAsync<T>(
        NetworkStream stream,
        int statusCode,
        string reasonPhrase,
        T payload,
        CancellationToken cancellationToken)
    {
        var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
        var headerText =
            $"HTTP/1.1 {statusCode} {reasonPhrase}\r\n" +
            "Content-Type: application/json; charset=utf-8\r\n" +
            $"Content-Length: {jsonBytes.Length}\r\n" +
            "Connection: close\r\n\r\n";

        var headerBytes = Encoding.ASCII.GetBytes(headerText);
        await stream.WriteAsync(headerBytes, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(jsonBytes, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private enum PairingCheckResult
    {
        Valid = 0,
        Invalid = 1,
        LockedOut = 2,
    }

    private sealed class PairingAttemptState
    {
        public int FailureCount { get; set; }

        public DateTimeOffset LastFailureUtc { get; set; } = DateTimeOffset.MinValue;

        public DateTimeOffset LockedUntilUtc { get; set; } = DateTimeOffset.MinValue;
    }

    private sealed record ParsedHttpRequest(
        string Method,
        string Path,
        Dictionary<string, string> Query,
        Dictionary<string, string> Headers,
        string Body);
}
