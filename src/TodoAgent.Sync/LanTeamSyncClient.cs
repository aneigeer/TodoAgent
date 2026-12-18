using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Serilog;
using TodoAgent.Domain.Abstractions;
using TodoAgent.Domain.Models;

namespace TodoAgent.Infrastructure.Sync;

/// <summary>
/// Connects a subordinate desktop instance to a leader's HTTPS <see cref="LanTeamSyncHost"/>
/// with SHA-256 certificate pinning (explicit or TOFU), optimistic concurrency, and offline edit queueing.
/// </summary>
public sealed class LanTeamSyncClient : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly ITodoRepository _localRepository;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly ILogger? _logger;
    private readonly SemaphoreSlim _pullLock = new(1, 1);
    private readonly ConcurrentDictionary<Guid, byte> _pendingPushTaskIds = new();
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _lastSyncedServerUpdatedAt = new();
    private readonly object _pinLock = new();

    private CancellationTokenSource? _pollCts;
    private long _lastRevision;
    private string _deviceCredential;
    private string? _pinnedCertificateFingerprint;

    public LanTeamSyncClient(
        ITodoRepository localRepository,
        HttpClient? httpClient = null,
        ILogger? logger = null,
        string? deviceCredential = null,
        string? expectedCertificateFingerprint = null)
    {
        ArgumentNullException.ThrowIfNull(localRepository);
        _localRepository = localRepository;
        _logger = logger;
        _deviceCredential = string.IsNullOrWhiteSpace(deviceCredential)
            ? LeaderPasscodeHasher.GenerateSessionToken()
            : deviceCredential.Trim();
        _pinnedCertificateFingerprint = NormalizeFingerprint(expectedCertificateFingerprint);

        if (httpClient is not null)
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }
        else
        {
            var handler = new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                SslOptions = new SslClientAuthenticationOptions
                {
                    RemoteCertificateValidationCallback = ValidateHostCertificate,
                },
            };
            _httpClient = new HttpClient(handler, disposeHandler: true) { Timeout = TimeSpan.FromSeconds(10) };
            _ownsHttpClient = true;
        }
    }

    public event EventHandler<SyncAppliedEventArgs>? SnapshotApplied;

    public event EventHandler<SyncConflictEventArgs>? SyncConflictDetected;

    public event EventHandler<string>? SyncError;

    public bool IsConnected { get; private set; }

    public string ConnectedHostUrl { get; private set; } = string.Empty;

    public string SessionToken { get; private set; } = string.Empty;

    public string DeviceCredential => _deviceCredential;

    public string? PinnedCertificateFingerprint
    {
        get { lock (_pinLock)
            {
                return _pinnedCertificateFingerprint;
            }
        }
    }

    public Guid ConnectedMemberId { get; private set; }

    public string ConnectedMemberName { get; private set; } = string.Empty;

    public IReadOnlyCollection<Guid> PendingPushTaskIds => _pendingPushTaskIds.Keys.ToArray();

    public void SetExpectedCertificateFingerprint(string? sha256Fingerprint)
    {
        lock (_pinLock)
        {
            _pinnedCertificateFingerprint = NormalizeFingerprint(sha256Fingerprint);
        }
    }

    public void MarkLocalChangePending(Guid taskId)
    {
        if (taskId != Guid.Empty)
        {
            _pendingPushTaskIds[taskId] = 0;
        }
    }

    public async Task<SyncServerInfo> FetchHealthAsync(
        string hostUrl, string pairingCode, CancellationToken cancellationToken = default)
    {
        using var req = CreateRequest(HttpMethod.Get, $"{NormalizeHostUrl(hostUrl)}/api/health", TeamSyncMapper.PairingCodeHeader, pairingCode);
        return await SendJsonAsync<SyncServerInfo>(req, "主机返回了空的健康状态响应。", cancellationToken).ConfigureAwait(false);
    }

    public async Task<(SyncJoinResponse Joined, SyncAppliedEventArgs InitialSync)> JoinAndStartAsync(
        string hostUrl,
        string pairingCode,
        string memberName,
        IReadOnlyList<string> skills,
        TimeSpan? pollInterval = null,
        CancellationToken cancellationToken = default,
        string? deviceCredential = null,
        string? expectedCertificateFingerprint = null)
    {
        if (string.IsNullOrWhiteSpace(memberName))
        {
            throw new ArgumentException("请填写你的姓名。", nameof(memberName));
        }

        Disconnect();
        if (!string.IsNullOrWhiteSpace(deviceCredential))
        {
            _deviceCredential = deviceCredential.Trim();
        }

        if (expectedCertificateFingerprint is not null)
        {
            SetExpectedCertificateFingerprint(expectedCertificateFingerprint);
        }

        var normalizedUrl = NormalizeHostUrl(hostUrl);
        using var req = CreateRequest(
            HttpMethod.Post,
            $"{normalizedUrl}/api/team/join",
            TeamSyncMapper.PairingCodeHeader,
            pairingCode,
            new SyncJoinRequest(memberName.Trim(), skills, _deviceCredential));
        var joined = await SendJsonAsync<SyncJoinResponse>(req, "主机未返回有效的加入响应。", cancellationToken).ConfigureAwait(false);

        ConnectedHostUrl = normalizedUrl;
        SessionToken = joined.SessionToken;
        ConnectedMemberId = joined.MemberId;
        ConnectedMemberName = joined.MemberName;
        _lastRevision = 0;

        var initialApplied = await PullNowAsync(cancellationToken).ConfigureAwait(false);
        IsConnected = true;

        var interval = pollInterval ?? TimeSpan.FromMilliseconds(1500);
        _pollCts = new CancellationTokenSource();
        var pollToken = _pollCts.Token;
        _ = Task.Run(() => PollLoopAsync(interval, pollToken), CancellationToken.None);

        _logger?.Information(
            "Joined HTTPS LAN Sync Host {Host} as Member={MemberName} ({MemberId}, Cert={Cert})",
            ConnectedHostUrl, joined.MemberName, joined.MemberId, PinnedCertificateFingerprint ?? "custom-http-client");

        return (joined, initialApplied);
    }

    public void Disconnect()
    {
        IsConnected = false;
        _pollCts?.Cancel();
        _pollCts?.Dispose();
        _pollCts = null;
        SessionToken = string.Empty;
        _lastRevision = 0;
    }

    public async Task<SyncAppliedEventArgs> PullNowAsync(CancellationToken cancellationToken = default)
    {
        await _pullLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var hostUrl = ConnectedHostUrl;
            var sessionToken = SessionToken;
            if (string.IsNullOrWhiteSpace(hostUrl) || string.IsNullOrWhiteSpace(sessionToken))
            {
                return new SyncAppliedEventArgs(_lastRevision, 0, 0, []);
            }

            await FlushPendingPushesCoreAsync(hostUrl, sessionToken, cancellationToken).ConfigureAwait(false);

            using var req = CreateRequest(
                HttpMethod.Get, $"{hostUrl}/api/sync/snapshot?since={_lastRevision}", TeamSyncMapper.MemberTokenHeader, sessionToken);
            var snapshot = await SendJsonAsync<SyncSnapshotResponse>(req, "主机返回了空的同步快照。", cancellationToken).ConfigureAwait(false);
            if (snapshot.Unchanged)
            {
                return new SyncAppliedEventArgs(snapshot.Revision, 0, 0, []);
            }

            var existingTasks = (await _localRepository.ListAllTasksAsync(cancellationToken).ConfigureAwait(false))
                .ToDictionary(t => t.Id);
            var plan = LanSnapshotReconciler.Reconcile(
                snapshot, ConnectedMemberId, existingTasks, _pendingPushTaskIds, _lastSyncedServerUpdatedAt);

            await _localRepository
                .ApplySyncSnapshotAsync(plan.MembersToUpsert, plan.TasksToUpsert, plan.TaskIdsToDelete, cancellationToken)
                .ConfigureAwait(false);
            _lastRevision = snapshot.Revision;

            foreach (var conflict in plan.Conflicts)
            {
                SyncConflictDetected?.Invoke(this, conflict);
            }

            if (plan.AppliedArgs.AddedCount > 0 || plan.AppliedArgs.UpdatedCount > 0)
            {
                SnapshotApplied?.Invoke(this, plan.AppliedArgs);
            }

            return plan.AppliedArgs;
        }
        finally
        {
            _pullLock.Release();
        }
    }

    public async Task<bool> PushTaskUpdateAsync(
        TodoItem updatedTask, CancellationToken cancellationToken = default, DateTimeOffset? expectedServerUpdatedAt = null)
    {
        ArgumentNullException.ThrowIfNull(updatedTask);
        var hostUrl = ConnectedHostUrl;
        var sessionToken = SessionToken;
        if (!IsConnected || string.IsNullOrWhiteSpace(hostUrl) || string.IsNullOrWhiteSpace(sessionToken))
        {
            _pendingPushTaskIds[updatedTask.Id] = 0;
            return false;
        }

        try
        {
            return await SendTaskUpdateCoreAsync(hostUrl, sessionToken, updatedTask, expectedServerUpdatedAt, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (IsTransientTransportError(ex, cancellationToken))
        {
            _pendingPushTaskIds[updatedTask.Id] = 0;
            throw;
        }
    }

    public void Dispose()
    {
        Disconnect();
        _pullLock.Dispose();
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }

    private bool ValidateHostCertificate(
        object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors sslPolicyErrors)
    {
        if (certificate is null)
        {
            return false;
        }

        var actualFingerprint = LanTlsCertificateHelper.ComputeSha256Fingerprint(certificate);
        lock (_pinLock)
        {
            if (string.IsNullOrEmpty(_pinnedCertificateFingerprint))
            {
                _pinnedCertificateFingerprint = actualFingerprint;
                return true;
            }

            return string.Equals(_pinnedCertificateFingerprint, actualFingerprint, StringComparison.OrdinalIgnoreCase);
        }
    }

    private async Task FlushPendingPushesCoreAsync(string hostUrl, string sessionToken, CancellationToken cancellationToken)
    {
        foreach (var taskId in _pendingPushTaskIds.Keys.ToArray())
        {
            var localTask = await _localRepository.GetByIdAsync(taskId, cancellationToken).ConfigureAwait(false);
            if (localTask is null)
            {
                _pendingPushTaskIds.TryRemove(taskId, out _);
                continue;
            }

            try
            {
                if (await SendTaskUpdateCoreAsync(hostUrl, sessionToken, localTask, null, cancellationToken).ConfigureAwait(false))
                {
                    _pendingPushTaskIds.TryRemove(taskId, out _);
                }
            }
            catch (Exception ex) when (IsTransientTransportError(ex, cancellationToken))
            {
                _logger?.Debug(ex, "Deferred pending sync push for task {TaskId}", taskId);
                break;
            }
            catch (InvalidOperationException ex)
            {
                _logger?.Warning(ex, "Pending sync push rejected for task {TaskId}", taskId);
                SyncConflictDetected?.Invoke(this, new SyncConflictEventArgs(
                    localTask.Id, localTask.Title, localTask.UpdatedAt, DateTimeOffset.UtcNow, $"本地修改推送被主机拒绝：{ex.Message}"));
            }
        }
    }

    private async Task<bool> SendTaskUpdateCoreAsync(
        string hostUrl, string sessionToken, TodoItem updatedTask, DateTimeOffset? explicitExpectedUpdatedAt, CancellationToken cancellationToken)
    {
        var expected = explicitExpectedUpdatedAt
            ?? (_lastSyncedServerUpdatedAt.TryGetValue(updatedTask.Id, out var known) ? known : null);
        using var req = CreateRequest(
            HttpMethod.Post,
            $"{hostUrl}/api/sync/task-update",
            TeamSyncMapper.MemberTokenHeader,
            sessionToken,
            new SyncTaskUpdateRequest(TeamSyncMapper.ToDto(updatedTask), expected));

        using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.Conflict)
        {
            var conflictErr = await ExtractErrorMessageAsync(resp, cancellationToken).ConfigureAwait(false);
            SyncConflictDetected?.Invoke(this, new SyncConflictEventArgs(
                updatedTask.Id, updatedTask.Title, updatedTask.UpdatedAt, DateTimeOffset.UtcNow, conflictErr));
            throw new InvalidOperationException(conflictErr);
        }

        await EnsureSuccessAsync(resp, cancellationToken).ConfigureAwait(false);
        var result = JsonSerializer.Deserialize<SyncTaskUpdateResponse>(
            await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false), JsonOptions);
        if (result is not { Accepted: true })
        {
            return false;
        }

        _pendingPushTaskIds.TryRemove(updatedTask.Id, out _);
        if (result.ServerUpdatedAt is { } serverUpdatedAt)
        {
            _lastSyncedServerUpdatedAt[updatedTask.Id] = serverUpdatedAt;
            if (serverUpdatedAt != updatedTask.UpdatedAt)
            {
                var aligned = TeamSyncMapper.FromDto(TeamSyncMapper.ToDto(updatedTask) with { UpdatedAt = serverUpdatedAt });
                await _localRepository.UpsertSnapshotAsync(aligned, cancellationToken).ConfigureAwait(false);
            }
        }

        return true;
    }

    private async Task PollLoopAsync(TimeSpan interval, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(interval, cancellationToken).ConfigureAwait(false);
                await PullNowAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger?.Debug(ex, "LAN sync poll transient error");
                SyncError?.Invoke(this, ex.Message);
            }
        }
    }

    private async Task<T> SendJsonAsync<T>(HttpRequestMessage request, string emptyMessage, CancellationToken cancellationToken)
    {
        using var resp = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(resp, cancellationToken).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize<T>(body, JsonOptions) ?? throw new InvalidOperationException(emptyMessage);
    }

    private static HttpRequestMessage CreateRequest(
        HttpMethod method, string url, string headerName, string headerValue, object? body = null)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.Add(headerName, headerValue.Trim());
        if (body is not null)
        {
            req.Content = new StringContent(JsonSerializer.Serialize(body, JsonOptions), Encoding.UTF8, "application/json");
        }

        return req;
    }

    private static bool IsTransientTransportError(Exception ex, CancellationToken ct) =>
        ex is HttpRequestException or TimeoutException or IOException || (ex is TaskCanceledException && !ct.IsCancellationRequested);

    private static string? NormalizeFingerprint(string? fp) =>
        string.IsNullOrWhiteSpace(fp) ? null : fp.Trim().ToUpperInvariant();

    private static string NormalizeHostUrl(string hostUrl)
    {
        var trimmed = hostUrl.Trim().TrimEnd('/');
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            return "https://" + trimmed["http://".Length..];
        }

        return trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? trimmed : "https://" + trimmed;
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(await ExtractErrorMessageAsync(response, cancellationToken).ConfigureAwait(false));
        }
    }

    private static async Task<string> ExtractErrorMessageAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var errEl) && errEl.ValueKind == JsonValueKind.String)
            {
                return errEl.GetString() ?? $"HTTP {(int)response.StatusCode}";
            }
        }
        catch (JsonException)
        {
            // Fall through to status summary.
        }

        return $"主机返回 HTTP {(int)response.StatusCode} ({response.ReasonPhrase})。";
    }
}
