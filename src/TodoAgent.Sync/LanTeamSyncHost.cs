using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TodoAgent.Domain.Abstractions;
using TodoAgent.Domain.Models;

namespace TodoAgent.Infrastructure.Sync;

/// <summary>
/// Embedded Kestrel HTTPS host lifecycle and revision coordinator for LAN team synchronization.
/// </summary>
public sealed class LanTeamSyncHost : IAsyncDisposable, IDisposable
{
    private const long MaxRequestBytes = 2 * 1024 * 1024;
    private const int DefaultMaxConcurrentConnections = 32;
    private const int DefaultMaxPairingFailures = 5;
    private static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan DefaultSessionTtl = TimeSpan.FromDays(7);

    private readonly ITeamSyncSessionStore? _sessionStore;
    private readonly TimeProvider _timeProvider;
    private readonly Serilog.ILogger? _logger;
    private readonly TimeSpan _requestTimeout;
    private readonly int _maxConcurrentConnections;
    private readonly LanTeamAccess _access;
    private readonly LanTeamSyncEndpoints _endpoints;
    private readonly string? _certificatePath;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly ConcurrentDictionary<Guid, long> _memberRevisions = new();

    private WebApplication? _app;
    private X509Certificate2? _tlsCertificate;
    private long _globalRevision = 1;
    private long _rosterRevision = 1;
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
        _sessionStore = sessionStore ?? repository as ITeamSyncSessionStore;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger;
        _requestTimeout = requestTimeout is { } t && t > TimeSpan.Zero ? t : DefaultRequestTimeout;
        var resolvedTtl = sessionTtl is { } ttl && ttl > TimeSpan.Zero ? ttl : DefaultSessionTtl;
        _maxConcurrentConnections = Math.Max(1, maxConcurrentConnections);
        _access = new LanTeamAccess(repository, _sessionStore, _timeProvider, Math.Max(1, maxPairingFailures));
        _endpoints = new LanTeamSyncEndpoints(this, repository, _sessionStore, _access, _timeProvider, resolvedTtl);
        _certificatePath = string.IsNullOrWhiteSpace(certificatePath) ? null : certificatePath.Trim();
    }

    public event EventHandler<RemoteTaskUpdatedEventArgs>? RemoteTaskUpdated;

    public event EventHandler<RemoteMemberJoinedEventArgs>? RemoteMemberJoined;

    public bool IsRunning { get; private set; }

    public int BoundPort { get; private set; }

    public string PairingCode => _access.PairingCode;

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

            _access.ResetPairingCode(pairingCode);
            if (_sessionStore is not null)
            {
                var revision = await _sessionStore.GetGlobalRevisionAsync(cancellationToken).ConfigureAwait(false);
                Interlocked.Exchange(ref _globalRevision, revision);
            }

            var (cert, fingerprint) = LanTlsCertificateHelper.LoadOrCreateServerCertificate(
                _timeProvider.GetUtcNow(), _certificatePath);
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
                options.Listen(IPAddress.Any, port, listenOptions => listenOptions.UseHttps(cert));
            });

            var app = builder.Build();
            _endpoints.Map(app);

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
            BoundPort, CertificateFingerprint, _certificatePath is not null);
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
        Guid? affectedAssigneeId = null, CancellationToken cancellationToken = default)
    {
        if (_sessionStore is not null)
        {
            var persisted = await _sessionStore.AdvanceSyncRevisionAsync(affectedAssigneeId, cancellationToken).ConfigureAwait(false);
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

    public Task RevokeMemberDeviceBindingAsync(Guid memberId, CancellationToken cancellationToken = default) =>
        _access.RevokeMemberDeviceBindingAsync(memberId, cancellationToken);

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

    internal async Task<long> GetGlobalRevisionAsync(CancellationToken cancellationToken)
    {
        var revision = _sessionStore is null
            ? CurrentRevision
            : await _sessionStore.GetGlobalRevisionAsync(cancellationToken).ConfigureAwait(false);
        AdvanceMax(ref _globalRevision, revision);
        return revision;
    }

    internal async Task<long> GetEffectiveMemberRevisionAsync(Guid memberId, CancellationToken cancellationToken)
    {
        if (_sessionStore is not null)
        {
            return await _sessionStore.GetEffectiveMemberRevisionAsync(memberId, cancellationToken).ConfigureAwait(false);
        }

        var rosterRev = Interlocked.Read(ref _rosterRevision);
        return _memberRevisions.TryGetValue(memberId, out var memberRev) ? Math.Max(rosterRev, memberRev) : rosterRev;
    }

    internal async Task<long> RecordMemberChangeRevisionAsync(
        Guid memberId, bool isRosterChange, CancellationToken cancellationToken)
    {
        var nextRev = _sessionStore is null
            ? AdvanceInMemoryRevision(isRosterChange ? null : memberId)
            : await GetEffectiveMemberRevisionAsync(memberId, cancellationToken).ConfigureAwait(false);
        AdvanceMax(ref _globalRevision, nextRev);
        return nextRev;
    }

    internal void SchedulePostResponseEvent(HttpContext context, Action notify, string eventName) =>
        context.Response.OnCompleted(() =>
        {
            try
            {
                notify();
            }
            catch (Exception ex)
            {
                _logger?.Warning(ex, "{EventName} subscriber threw an exception", eventName);
            }

            return Task.CompletedTask;
        });

    internal void RaiseMemberJoined(Guid memberId, string memberName) =>
        RemoteMemberJoined?.Invoke(this, new RemoteMemberJoinedEventArgs(memberId, memberName));

    internal void RaiseTaskUpdated(Guid memberId, string memberName, TodoItem task) =>
        RemoteTaskUpdated?.Invoke(this, new RemoteTaskUpdatedEventArgs(memberId, memberName, task.Id, task.Title, task.Status));

    private long AdvanceInMemoryRevision(Guid? affectedAssigneeId)
    {
        var next = Interlocked.Increment(ref _globalRevision);
        if (affectedAssigneeId is { } aid && aid != Guid.Empty)
        {
            _memberRevisions.AddOrUpdate(aid, next, (_, prev) => Math.Max(prev, next));
        }
        else
        {
            AdvanceMax(ref _rosterRevision, next);
        }

        return next;
    }

    private static void AdvanceMax(ref long target, long value)
    {
        var current = Interlocked.Read(ref target);
        while (value > current)
        {
            var observed = Interlocked.CompareExchange(ref target, value, current);
            if (observed == current)
            {
                return;
            }

            current = observed;
        }
    }
}
