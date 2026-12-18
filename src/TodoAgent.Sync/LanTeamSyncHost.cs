using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TodoAgent.Domain.Abstractions;
using TodoAgent.Domain.Models;
using TodoAgent.Domain.Team;
using TodoAgent.Domain.Validation;

namespace TodoAgent.Infrastructure.Sync;

/// <summary>
/// Embedded zero-admin HTTPS/TLS LAN sync host powered by ASP.NET Core Kestrel.
/// Provides RFC-compliant HTTP/1.1 (chunked transfer, Expect-continue, body limits),
/// auto-generated self-signed ECDSA TLS with SHA-256 certificate fingerprinting,
/// atomic BEGIN IMMEDIATE join (zero TOCTOU), TTL-bounded persisted sessions,
/// optimistic-concurrency task updates (HTTP 409 on stale write), per-member revisions,
/// bounded IP rate-limiting with periodic eviction, and graceful shutdown draining.
/// </summary>
public sealed class LanTeamSyncHost : IAsyncDisposable, IDisposable
{
    private const long MaxRequestBytes = 2 * 1024 * 1024;
    private const int MinDeviceCredentialLength = 16;
    private const int DefaultMaxConcurrentConnections = 32;
    private const int DefaultMaxPairingFailures = 5;
    private const int MaxTrackedIpEntries = 4096;
    private static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan DefaultSessionTtl = TimeSpan.FromDays(7);
    private static readonly TimeSpan PairingFailureWindow = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan BasePairingLockout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaxPairingLockout = TimeSpan.FromMinutes(10);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly ITodoRepository _repository;
    private readonly ITeamSyncSessionStore? _sessionStore;
    private readonly TimeProvider _timeProvider;
    private readonly Serilog.ILogger? _logger;
    private readonly TimeSpan _requestTimeout;
    private readonly TimeSpan _sessionTtl;
    private readonly int _maxConcurrentConnections;
    private readonly int _maxPairingFailures;
    private readonly string? _certificatePath;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);

    private readonly ConcurrentDictionary<Guid, TeamSyncSessionRecord> _fallbackSessionsByMember = new();
    private readonly object _pairingLock = new();
    private readonly Dictionary<string, PairingAttemptState> _pairingAttemptsByIp = new(StringComparer.Ordinal);
    private readonly Queue<DateTimeOffset> _recentPairingFailures = new();
    private readonly ConcurrentDictionary<Guid, long> _memberRevisions = new();

    private WebApplication? _app;
    private X509Certificate2? _tlsCertificate;
    private long _globalRevision = 1;
    private long _rosterRevision = 1;
    private string _pairingCode = string.Empty;
    private DateTimeOffset _lastIpEvictionUtc = DateTimeOffset.MinValue;
    private bool _disposed;

    public LanTeamSyncHost(
        ITodoRepository repository,
        TimeProvider? timeProvider = null,
        Serilog.ILogger? logger = null,
        ITeamSyncSessionStore? sessionStore = null,
        TimeSpan? requestTimeout = null,
        int maxConcurrentConnections = DefaultMaxConcurrentConnections,
        int maxPairingFailures = DefaultMaxPairingFailures,
        TimeSpan? sessionTtl = null,
        string? certificatePath = null)
    {
        ArgumentNullException.ThrowIfNull(repository);
        _repository = repository;
        _sessionStore = sessionStore ?? repository as ITeamSyncSessionStore;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger;
        _requestTimeout = requestTimeout is { } t && t > TimeSpan.Zero ? t : DefaultRequestTimeout;
        _sessionTtl = sessionTtl is { } ttl && ttl > TimeSpan.Zero ? ttl : DefaultSessionTtl;
        _maxConcurrentConnections = Math.Max(1, maxConcurrentConnections);
        _maxPairingFailures = Math.Max(1, maxPairingFailures);
        _certificatePath = string.IsNullOrWhiteSpace(certificatePath) ? null : certificatePath.Trim();
    }

    public event EventHandler<RemoteTaskUpdatedEventArgs>? RemoteTaskUpdated;

    public event EventHandler<RemoteMemberJoinedEventArgs>? RemoteMemberJoined;

    public bool IsRunning { get; private set; }

    public int BoundPort { get; private set; }

    public string PairingCode => _pairingCode;

    public string CertificateFingerprint { get; private set; } = string.Empty;

    public long CurrentRevision => Interlocked.Read(ref _globalRevision);

    public IReadOnlyList<string> AccessibleUrls => IsRunning ? LanNetworkHelper.GetBindableUrls(BoundPort) : [];

    public async Task StartAsync(int port, string pairingCode, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(pairingCode))
        {
            throw new ArgumentException("Pairing code cannot be empty.", nameof(pairingCode));
        }

        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsRunning)
            {
                return;
            }

            _pairingCode = pairingCode.Trim();
            lock (_pairingLock)
            {
                _pairingAttemptsByIp.Clear();
                _recentPairingFailures.Clear();
                _lastIpEvictionUtc = DateTimeOffset.MinValue;
            }

            if (_sessionStore is not null)
            {
                var revision = await _sessionStore.GetGlobalRevisionAsync(cancellationToken).ConfigureAwait(false);
                Interlocked.Exchange(ref _globalRevision, revision);
            }

            var (cert, fingerprint) = LanTlsCertificateHelper.LoadOrCreateServerCertificate(
                _timeProvider.GetUtcNow(),
                _certificatePath);
            _tlsCertificate = cert;
            CertificateFingerprint = fingerprint;

            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseKestrel(options =>
            {
                options.AddServerHeader = false;
                options.Limits.MaxRequestBodySize = MaxRequestBytes;
                options.Limits.MaxConcurrentConnections = _maxConcurrentConnections;
                options.Limits.RequestHeadersTimeout = _requestTimeout;
                options.Limits.KeepAliveTimeout = _requestTimeout;
                options.Listen(IPAddress.Any, port, listenOptions =>
                {
                    listenOptions.UseHttps(cert);
                });
            });

            var app = builder.Build();
            MapRoutes(app);

            try
            {
                await app.StartAsync(cancellationToken).ConfigureAwait(false);
                var addresses = app.Services.GetRequiredService<IServer>()
                    .Features.Get<IServerAddressesFeature>()?.Addresses;
                var boundUri = addresses?.Select(a => new Uri(a.Replace("[::]", "127.0.0.1", StringComparison.Ordinal)))
                    .FirstOrDefault();
                BoundPort = boundUri?.Port ?? port;
                _app = app;
                IsRunning = true;
            }
            catch
            {
                await app.DisposeAsync().ConfigureAwait(false);
                _tlsCertificate?.Dispose();
                _tlsCertificate = null;
                CertificateFingerprint = string.Empty;
                throw;
            }
        }
        finally
        {
            _lifecycleGate.Release();
        }

        _logger?.Information(
            "LAN Team Sync Host (Kestrel HTTPS) started on port {Port} (CertSHA256={Fingerprint}, Persisted={Persisted})",
            BoundPort,
            CertificateFingerprint,
            _certificatePath is not null);
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return;
        }

        WebApplication? appToStop;
        X509Certificate2? certToDispose;

        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!IsRunning)
            {
                return;
            }

            IsRunning = false;
            appToStop = _app;
            certToDispose = _tlsCertificate;
            _app = null;
            _tlsCertificate = null;
            CertificateFingerprint = string.Empty;
        }
        finally
        {
            _lifecycleGate.Release();
        }

        if (appToStop is not null)
        {
            try
            {
                using var shutdownCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                shutdownCts.CancelAfter(TimeSpan.FromSeconds(5));
                await appToStop.StopAsync(shutdownCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                // Shutdown deadline elapsed.
            }
            finally
            {
                await appToStop.DisposeAsync().ConfigureAwait(false);
            }
        }

        certToDispose?.Dispose();
        _logger?.Information("LAN Team Sync Host stopped cleanly.");
    }

    public async Task<long> NotifyLocalDataChangedAsync(
        Guid? affectedAssigneeId = null,
        CancellationToken cancellationToken = default)
    {
        if (_sessionStore is not null)
        {
            var persisted = await _sessionStore
                .AdvanceSyncRevisionAsync(affectedAssigneeId, cancellationToken)
                .ConfigureAwait(false);
            AdvanceMax(ref _globalRevision, persisted);
            if (affectedAssigneeId is { } aid && aid != Guid.Empty)
            {
                _memberRevisions.AddOrUpdate(aid, persisted, (_, prev) => Math.Max(prev, persisted));
            }
            else
            {
                AdvanceMax(ref _rosterRevision, persisted);
            }

            return persisted;
        }

        return AdvanceInMemoryRevision(affectedAssigneeId);
    }

    private long AdvanceInMemoryRevision(Guid? affectedAssigneeId)
    {
        var next = Interlocked.Increment(ref _globalRevision);
        if (affectedAssigneeId is { } aid && aid != Guid.Empty)
        {
            _memberRevisions.AddOrUpdate(aid, next, (_, prev) => Math.Max(prev, next));
        }
        else
        {
            // Roster-wide or unassigned broadcast: advance global roster baseline for all members.
            AdvanceMax(ref _rosterRevision, next);
        }

        return next;
    }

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

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        await StopAsync().ConfigureAwait(false);
        _disposed = true;
        _lifecycleGate.Dispose();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        var app = Interlocked.Exchange(ref _app, null);
        var cert = Interlocked.Exchange(ref _tlsCertificate, null);
        IsRunning = false;
        CertificateFingerprint = string.Empty;

        if (app is not null)
        {
            // Non-blocking shutdown fallback for synchronous IDisposable containers (prefer DisposeAsync).
            _ = Task.Run(async () =>
            {
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await app.StopAsync(cts.Token).ConfigureAwait(false);
                }
                catch
                {
                    // Best-effort non-blocking teardown.
                }
                finally
                {
                    await app.DisposeAsync().ConfigureAwait(false);
                    cert?.Dispose();
                }
            });
        }
        else
        {
            cert?.Dispose();
        }

        _lifecycleGate.Dispose();
    }

    private void MapRoutes(WebApplication app)
    {
        app.MapGet("/api/health", HandleHealthAsync);
        app.MapPost("/api/team/join", HandleJoinAsync);
        app.MapGet("/api/sync/snapshot", HandleSnapshotAsync);
        app.MapPost("/api/sync/task-update", HandleTaskUpdateAsync);
    }

    private async Task HandleHealthAsync(HttpContext context)
    {
        var remoteIp = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var authOutcome = ValidatePairingCodeWithRateLimit(context.Request.Headers, remoteIp);
        if (authOutcome == PairingCheckResult.LockedOut)
        {
            await WriteJsonAsync(context, StatusCodes.Status429TooManyRequests, new { error = "配对码错误次数过多，已触发临时限流，请稍后再试。" })
                .ConfigureAwait(false);
            return;
        }

        if (authOutcome != PairingCheckResult.Valid)
        {
            await WriteJsonAsync(context, StatusCodes.Status401Unauthorized, new { error = "配对码无效，请核对领导端显示的 6 位配对码。" })
                .ConfigureAwait(false);
            return;
        }

        var members = await _repository.ListTeamMembersAsync(activeOnly: true, context.RequestAborted).ConfigureAwait(false);
        var leader = members.FirstOrDefault(m => m.IsLeader)?.Name ?? "领导端";
        var revision = _sessionStore is null ? CurrentRevision
            : await _sessionStore.GetGlobalRevisionAsync(context.RequestAborted).ConfigureAwait(false);
        AdvanceMax(ref _globalRevision, revision);
        var info = new SyncServerInfo(leader, members.Count, revision, "3.0-tls");
        await WriteJsonAsync(context, StatusCodes.Status200OK, info).ConfigureAwait(false);
    }

    private async Task HandleJoinAsync(HttpContext context)
    {
        var remoteIp = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var authOutcome = ValidatePairingCodeWithRateLimit(context.Request.Headers, remoteIp);
        if (authOutcome == PairingCheckResult.LockedOut)
        {
            await WriteJsonAsync(context, StatusCodes.Status429TooManyRequests, new { error = "配对码错误次数过多，已触发临时限流，请稍后再试。" })
                .ConfigureAwait(false);
            return;
        }

        if (authOutcome != PairingCheckResult.Valid)
        {
            await WriteJsonAsync(context, StatusCodes.Status401Unauthorized, new { error = "配对码无效，无法加入团队。" })
                .ConfigureAwait(false);
            return;
        }

        SyncJoinRequest? joinReq;
        try
        {
            joinReq = await JsonSerializer.DeserializeAsync<SyncJoinRequest>(context.Request.Body, JsonOptions, context.RequestAborted)
                .ConfigureAwait(false);
        }
        catch (JsonException)
        {
            await WriteJsonAsync(context, StatusCodes.Status400BadRequest, new { error = "Invalid JSON payload." })
                .ConfigureAwait(false);
            return;
        }

        if (joinReq is null || string.IsNullOrWhiteSpace(joinReq.MemberName))
        {
            await WriteJsonAsync(context, StatusCodes.Status400BadRequest, new { error = "请填写你的姓名后再加入团队。" })
                .ConfigureAwait(false);
            return;
        }

        if (string.IsNullOrWhiteSpace(joinReq.DeviceCredential)
            || joinReq.DeviceCredential.Trim().Length < MinDeviceCredentialLength)
        {
            await WriteJsonAsync(context, StatusCodes.Status400BadRequest, new { error = "缺少有效的设备绑定凭证，无法加入团队。" })
                .ConfigureAwait(false);
            return;
        }

        var now = _timeProvider.GetUtcNow();
        var expiresAt = now + _sessionTtl;
        var deviceHash = TeamSyncMapper.ComputeCredentialHash(joinReq.DeviceCredential);
        var sessionToken = LeaderPasscodeHasher.GenerateSessionToken();
        var sessionTokenHash = TeamSyncMapper.ComputeCredentialHash(sessionToken);

        AtomicJoinResult joinResult;
        try
        {
            joinResult = await AtomicJoinAsync(
                joinReq.MemberName.Trim(),
                joinReq.Skills ?? [],
                deviceHash,
                sessionTokenHash,
                now,
                expiresAt,
                context.RequestAborted).ConfigureAwait(false);
        }
        catch (DomainException ex)
        {
            await WriteJsonAsync(context, StatusCodes.Status400BadRequest, new { error = ex.Message }).ConfigureAwait(false);
            return;
        }

        if (joinResult.Outcome == AtomicJoinOutcome.LeaderImpersonationBlocked)
        {
            await WriteJsonAsync(
                context,
                StatusCodes.Status403Forbidden,
                new { error = "该姓名为团队领导账号，外部设备不可通过下属配对码冒充领导身份。" }).ConfigureAwait(false);
            return;
        }

        if (joinResult.Outcome == AtomicJoinOutcome.BoundToAnotherDevice || joinResult.Member is null)
        {
            await WriteJsonAsync(
                context,
                StatusCodes.Status403Forbidden,
                new { error = "该成员身份已绑定其他设备，禁止同名接管；如需更换设备，请由领导端重置绑定。" }).ConfigureAwait(false);
            return;
        }

        var member = joinResult.Member;
        var nextRev = _sessionStore is null
            ? AdvanceInMemoryRevision(null)
            : await GetEffectiveMemberRevisionAsync(member.Id, context.RequestAborted).ConfigureAwait(false);
        AdvanceMax(ref _globalRevision, nextRev);

        // Fire subscriber notifications AFTER HTTP 200 is flushed so listener errors never disrupt the client response.
        context.Response.OnCompleted(() =>
        {
            try
            {
                RemoteMemberJoined?.Invoke(this, new RemoteMemberJoinedEventArgs(member.Id, member.Name));
            }
            catch (Exception ex)
            {
                _logger?.Warning(ex, "RemoteMemberJoined subscriber threw an exception");
            }

            return Task.CompletedTask;
        });

        await WriteJsonAsync(
            context,
            StatusCodes.Status200OK,
            new SyncJoinResponse(member.Id, member.Name, sessionToken, joinResult.LeaderName, nextRev)).ConfigureAwait(false);
    }

    private async Task HandleSnapshotAsync(HttpContext context)
    {
        var authenticatedMember = await AuthenticateMemberTokenAsync(context.Request.Headers, context.RequestAborted)
            .ConfigureAwait(false);
        if (authenticatedMember is null)
        {
            await WriteJsonAsync(
                context,
                StatusCodes.Status401Unauthorized,
                new { error = "成员会话凭证无效或已过期，请重新加入团队。" }).ConfigureAwait(false);
            return;
        }

        var memberRev = await GetEffectiveMemberRevisionAsync(authenticatedMember.Id, context.RequestAborted)
            .ConfigureAwait(false);
        if (context.Request.Query.TryGetValue("since", out var sinceValues)
            && long.TryParse(sinceValues.FirstOrDefault(), out var sinceRev)
            && sinceRev > 0
            && sinceRev == memberRev)
        {
            var unchanged = new SyncSnapshotResponse(memberRev, Unchanged: true, [], []);
            await WriteJsonAsync(context, StatusCodes.Status200OK, unchanged).ConfigureAwait(false);
            return;
        }

        var members = await _repository.ListTeamMembersAsync(activeOnly: true, context.RequestAborted).ConfigureAwait(false);
        // Scoped SQL query instead of loading the entire database into memory.
        var scopedTasks = await _repository.ListTasksByAssigneeAsync(authenticatedMember.Id, context.RequestAborted)
            .ConfigureAwait(false);

        var snapshot = new SyncSnapshotResponse(
            Revision: memberRev,
            Unchanged: false,
            Members: members.Select(TeamSyncMapper.ToDto).ToList(),
            Tasks: scopedTasks.Select(TeamSyncMapper.ToDto).ToList());

        await WriteJsonAsync(context, StatusCodes.Status200OK, snapshot).ConfigureAwait(false);
    }

    private async Task HandleTaskUpdateAsync(HttpContext context)
    {
        var authenticatedMember = await AuthenticateMemberTokenAsync(context.Request.Headers, context.RequestAborted)
            .ConfigureAwait(false);
        if (authenticatedMember is null)
        {
            await WriteJsonAsync(
                context,
                StatusCodes.Status401Unauthorized,
                new { error = "成员会话凭证无效或已过期，请重新加入团队。" }).ConfigureAwait(false);
            return;
        }

        SyncTaskUpdateRequest? updateReq;
        try
        {
            updateReq = await JsonSerializer.DeserializeAsync<SyncTaskUpdateRequest>(
                context.Request.Body, JsonOptions, context.RequestAborted).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            await WriteJsonAsync(context, StatusCodes.Status400BadRequest, new { error = "Invalid JSON payload." })
                .ConfigureAwait(false);
            return;
        }

        if (updateReq?.Task is null)
        {
            await WriteJsonAsync(context, StatusCodes.Status400BadRequest, new { error = "Missing task payload." })
                .ConfigureAwait(false);
            return;
        }

        if (!Enum.IsDefined(updateReq.Task.Status))
        {
            await WriteJsonAsync(
                context,
                StatusCodes.Status400BadRequest,
                new { error = $"非法的任务状态值：{(int)updateReq.Task.Status}。" }).ConfigureAwait(false);
            return;
        }

        if (!Enum.IsDefined(updateReq.Task.Priority))
        {
            await WriteJsonAsync(
                context,
                StatusCodes.Status400BadRequest,
                new { error = $"非法的任务优先级值：{(int)updateReq.Task.Priority}。" }).ConfigureAwait(false);
            return;
        }

        TodoItem incoming;
        try
        {
            incoming = TeamSyncMapper.FromDto(updateReq.Task);
        }
        catch (DomainException ex)
        {
            await WriteJsonAsync(context, StatusCodes.Status400BadRequest, new { error = ex.Message }).ConfigureAwait(false);
            return;
        }

        var serverNow = _timeProvider.GetUtcNow();
        TodoItem updatedItem;
        try
        {
            if (_sessionStore is not null)
            {
                // Single BEGIN IMMEDIATE SQLite transaction: eliminates HTTP 409 TOCTOU lost updates.
                var updateResult = await _sessionStore.AtomicUpdateTaskAsync(
                    authenticatedMember.Id,
                    authenticatedMember.Name,
                    incoming,
                    updateReq.ExpectedUpdatedAt,
                    serverNow,
                    context.RequestAborted).ConfigureAwait(false);

                if (updateResult.Outcome == AtomicTaskUpdateOutcome.Forbidden)
                {
                    await WriteJsonAsync(
                        context,
                        StatusCodes.Status403Forbidden,
                        new { error = updateResult.ErrorMessage ?? "只能更新指派给自己的任务。" }).ConfigureAwait(false);
                    return;
                }

                if (updateResult.Outcome == AtomicTaskUpdateOutcome.QuotaExceeded)
                {
                    await WriteJsonAsync(context, StatusCodes.Status429TooManyRequests,
                        new { error = $"成员端已达到 {TeamSyncLimits.MaxMemberCreatedTasks} 条自建任务上限。" }).ConfigureAwait(false);
                    return;
                }

                if (updateResult.Outcome == AtomicTaskUpdateOutcome.Conflict)
                {
                    await WriteJsonAsync(
                        context,
                        StatusCodes.Status409Conflict,
                        new
                        {
                            error = updateResult.ErrorMessage ?? "任务已在服务端被更新，请先同步最新快照后再提交修改。",
                            serverUpdatedAt = updateResult.ServerUpdatedAt,
                        }).ConfigureAwait(false);
                    return;
                }

                updatedItem = updateResult.Task!;
            }
            else
            {
                var existing = await _repository.GetByIdAsync(incoming.Id, context.RequestAborted).ConfigureAwait(false);
                if (existing is null)
                {
                    var memberTasks = await _repository.ListTasksByAssigneeAsync(authenticatedMember.Id, context.RequestAborted)
                        .ConfigureAwait(false);
                    if (memberTasks.Count(item => item.AssignedById is null) >= TeamSyncLimits.MaxMemberCreatedTasks)
                    {
                        await WriteJsonAsync(context, StatusCodes.Status429TooManyRequests,
                            new { error = $"成员端已达到 {TeamSyncLimits.MaxMemberCreatedTasks} 条自建任务上限。" }).ConfigureAwait(false);
                        return;
                    }

                    if (!TodoItem.CanTransition(TodoStatus.Pending, incoming.Status))
                    {
                        throw new DomainException(
                            "INVALID_STATUS_TRANSITION",
                            $"Cannot create task directly in status {incoming.Status}.");
                    }

                    var personalTask = TodoItem.Rehydrate(
                        incoming.Id,
                        incoming.Title,
                        incoming.Notes,
                        incoming.Status,
                        incoming.Priority,
                        incoming.DueDate,
                        incoming.Tags,
                        incoming.SubTasks,
                        serverNow,
                        serverNow,
                        incoming.Status == TodoStatus.Completed ? serverNow : null,
                        authenticatedMember.Id,
                        authenticatedMember.Name,
                        assignedById: null,
                        assignedByName: null);

                    await _repository.UpsertSnapshotAsync(personalTask, context.RequestAborted).ConfigureAwait(false);
                    updatedItem = personalTask;
                }
                else
                {
                    if (existing.AssigneeId != authenticatedMember.Id)
                    {
                        await WriteJsonAsync(context, StatusCodes.Status403Forbidden, new { error = "只能更新指派给自己的任务。" })
                            .ConfigureAwait(false);
                        return;
                    }

                    if (updateReq.ExpectedUpdatedAt is { } expectedUpdatedAt
                        && existing.UpdatedAt != expectedUpdatedAt.ToUniversalTime())
                    {
                        await WriteJsonAsync(
                            context,
                            StatusCodes.Status409Conflict,
                            new
                            {
                                error = $"任务「{existing.Title}」已在服务端被更新，请先同步最新快照后再提交修改。",
                                serverUpdatedAt = existing.UpdatedAt,
                            }).ConfigureAwait(false);
                        return;
                    }

                    if (!existing.CanTransitionTo(incoming.Status))
                    {
                        throw new DomainException(
                            "INVALID_STATUS_TRANSITION",
                            $"Cannot transition task from {existing.Status} to {incoming.Status}.");
                    }

                    var effectiveUpdatedAt = serverNow > existing.UpdatedAt
                        ? serverNow
                        : existing.UpdatedAt.AddTicks(1);

                    var completedAt = incoming.Status switch
                    {
                        TodoStatus.Completed => existing.Status == TodoStatus.Completed
                            ? (existing.CompletedAt ?? serverNow)
                            : serverNow,
                        TodoStatus.Pending or TodoStatus.InProgress => null,
                        _ => existing.CompletedAt,
                    };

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

                    await _repository.UpsertSnapshotAsync(sanitized, context.RequestAborted).ConfigureAwait(false);
                    updatedItem = sanitized;
                }
            }
        }
        catch (DomainException ex)
        {
            await WriteJsonAsync(context, StatusCodes.Status400BadRequest, new { error = ex.Message }).ConfigureAwait(false);
            return;
        }

        var nextRev = _sessionStore is null
            ? AdvanceInMemoryRevision(authenticatedMember.Id)
            : await GetEffectiveMemberRevisionAsync(authenticatedMember.Id, context.RequestAborted).ConfigureAwait(false);
        AdvanceMax(ref _globalRevision, nextRev);
        var updatedCopy = updatedItem;
        context.Response.OnCompleted(() =>
        {
            try
            {
                RemoteTaskUpdated?.Invoke(
                    this,
                    new RemoteTaskUpdatedEventArgs(
                        authenticatedMember.Id,
                        authenticatedMember.Name,
                        updatedCopy.Id,
                        updatedCopy.Title,
                        updatedCopy.Status));
            }
            catch (Exception ex)
            {
                _logger?.Warning(ex, "RemoteTaskUpdated subscriber threw an exception");
            }

            return Task.CompletedTask;
        });

        await WriteJsonAsync(
            context,
            StatusCodes.Status200OK,
            new SyncTaskUpdateResponse(true, nextRev, "已同步到领导端", updatedCopy.UpdatedAt)).ConfigureAwait(false);
    }

    private async Task<long> GetEffectiveMemberRevisionAsync(Guid memberId, CancellationToken cancellationToken)
    {
        if (_sessionStore is not null)
        {
            return await _sessionStore
                .GetEffectiveMemberRevisionAsync(memberId, cancellationToken)
                .ConfigureAwait(false);
        }

        var rosterRev = Interlocked.Read(ref _rosterRevision);
        return _memberRevisions.TryGetValue(memberId, out var memberRev)
            ? Math.Max(rosterRev, memberRev)
            : rosterRev;
    }

    private async Task<AtomicJoinResult> AtomicJoinAsync(
        string requestedName,
        IReadOnlyList<string> skills,
        string deviceHash,
        string sessionTokenHash,
        DateTimeOffset now,
        DateTimeOffset expiresAt,
        CancellationToken cancellationToken)
    {
        if (_sessionStore is not null)
        {
            return await _sessionStore.AtomicJoinSubordinateAsync(
                requestedName,
                skills,
                deviceHash,
                sessionTokenHash,
                now,
                expiresAt,
                cancellationToken).ConfigureAwait(false);
        }

        // Fallback serialized path when non-SQLite mock repository is used.
        var members = await _repository.ListTeamMembersAsync(activeOnly: false, cancellationToken).ConfigureAwait(false);
        var leaderName = members.FirstOrDefault(m => m.IsLeader)?.Name ?? "领导";
        var existing = members.FirstOrDefault(m => string.Equals(m.Name, requestedName, StringComparison.OrdinalIgnoreCase));
        if (existing is { IsLeader: true })
        {
            return new AtomicJoinResult(AtomicJoinOutcome.LeaderImpersonationBlocked, null, leaderName);
        }

        if (existing is not null
            && _fallbackSessionsByMember.TryGetValue(existing.Id, out var binding)
            && !FixedTimeEqualsAscii(binding.DeviceCredentialHash, deviceHash))
        {
            return new AtomicJoinResult(AtomicJoinOutcome.BoundToAnotherDevice, null, leaderName);
        }

        TeamMember member;
        if (existing is not null)
        {
            existing.UpdateProfile(existing.Name, TeamRole.Member, skills.Count > 0 ? skills : existing.Skills, true);
            member = existing;
        }
        else
        {
            member = TeamMember.Create(requestedName, TeamRole.Member, now, skills);
        }

        await _repository.UpsertTeamMemberAsync(member, cancellationToken).ConfigureAwait(false);
        _fallbackSessionsByMember[member.Id] = new TeamSyncSessionRecord(member.Id, deviceHash, sessionTokenHash, now, expiresAt);
        return new AtomicJoinResult(AtomicJoinOutcome.Succeeded, member, leaderName);
    }

    private async Task<TeamMember?> AuthenticateMemberTokenAsync(
        IHeaderDictionary headers,
        CancellationToken cancellationToken)
    {
        var token = headers[TeamSyncMapper.MemberTokenHeader].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        var tokenHash = TeamSyncMapper.ComputeCredentialHash(token);
        TeamSyncSessionRecord? session;
        if (_sessionStore is not null)
        {
            session = await _sessionStore.GetSessionByTokenHashAsync(tokenHash, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            session = _fallbackSessionsByMember.Values.FirstOrDefault(s => FixedTimeEqualsAscii(s.SessionTokenHash, tokenHash));
        }

        if (session is null)
        {
            return null;
        }

        // Enforce real session token TTL expiration.
        var now = _timeProvider.GetUtcNow();
        if (session.ExpiresAt is { } expiresAt && now >= expiresAt)
        {
            return null;
        }

        var member = await _repository.GetTeamMemberByIdAsync(session.MemberId, cancellationToken).ConfigureAwait(false);
        return member is { IsActive: true, IsLeader: false } ? member : null;
    }

    private PairingCheckResult ValidatePairingCodeWithRateLimit(IHeaderDictionary headers, string remoteIp)
    {
        var now = _timeProvider.GetUtcNow();
        lock (_pairingLock)
        {
            while (_recentPairingFailures.TryPeek(out var failure) && now - failure >= PairingFailureWindow)
            {
                _recentPairingFailures.Dequeue();
            }

            if (_recentPairingFailures.Count >= 100) return PairingCheckResult.LockedOut;

            EvictStaleIpEntriesIfNeeded(now);
            if (!_pairingAttemptsByIp.TryGetValue(remoteIp, out var state))
            {
                if (_pairingAttemptsByIp.Count >= MaxTrackedIpEntries) return PairingCheckResult.LockedOut;
                state = new PairingAttemptState();
                _pairingAttemptsByIp.Add(remoteIp, state);
            }

            if (state.LockedUntilUtc > now) return PairingCheckResult.LockedOut;
            if (IsPairingCodeValid(headers))
            {
                _pairingAttemptsByIp.Remove(remoteIp);
                return PairingCheckResult.Valid;
            }

            _recentPairingFailures.Enqueue(now);
            if (now - state.LastFailureUtc > PairingFailureWindow) state.FailureCount = 0;
            state.FailureCount++;
            state.LastFailureUtc = now;
            if (state.FailureCount >= _maxPairingFailures)
            {
                var exponent = Math.Min(state.FailureCount - _maxPairingFailures, 5);
                var lockoutSeconds = Math.Min(BasePairingLockout.TotalSeconds * Math.Pow(2, exponent),
                    MaxPairingLockout.TotalSeconds);
                state.LockedUntilUtc = now.AddSeconds(lockoutSeconds);
            }

            return PairingCheckResult.Invalid;
        }
    }

    private void EvictStaleIpEntriesIfNeeded(DateTimeOffset now)
    {
        if (now - _lastIpEvictionUtc < PairingFailureWindow) return;
        _lastIpEvictionUtc = now;
        var staleThreshold = now - (PairingFailureWindow * 2);
        foreach (var (ip, entry) in _pairingAttemptsByIp)
        {
            if (entry.LockedUntilUtc <= now && entry.LastFailureUtc < staleThreshold)
            {
                _pairingAttemptsByIp.Remove(ip);
            }
        }
    }

    private static void AdvanceMax(ref long target, long value)
    {
        var current = Interlocked.Read(ref target);
        while (value > current)
        {
            var observed = Interlocked.CompareExchange(ref target, value, current);
            if (observed == current) return;
            current = observed;
        }
    }

    private bool IsPairingCodeValid(IHeaderDictionary headers)
    {
        var provided = headers[TeamSyncMapper.PairingCodeHeader].FirstOrDefault();
        if (string.IsNullOrEmpty(provided))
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

    private static Task WriteJsonAsync<T>(HttpContext context, int statusCode, T payload)
    {
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "application/json; charset=utf-8";
        return JsonSerializer.SerializeAsync(context.Response.Body, payload, JsonOptions, context.RequestAborted);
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
}
