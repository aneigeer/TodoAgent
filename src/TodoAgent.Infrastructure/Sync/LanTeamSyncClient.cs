using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Serilog;
using TodoAgent.Domain.Abstractions;
using TodoAgent.Domain.Models;
using TodoAgent.Domain.Team;

namespace TodoAgent.Infrastructure.Sync;

/// <summary>
/// Connects a subordinate desktop instance to a Leader's <see cref="LanTeamSyncHost"/> over loopback or LAN.
/// Uses a device-bound credential to join safely, serializes pulls with a semaphore, applies snapshots
/// atomically in a single SQLite transaction, and protects newer/unpushed local edits from stale overwrite.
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

    private CancellationTokenSource? _pollCts;
    private long _lastRevision;
    private string _deviceCredential;

    public LanTeamSyncClient(
        ITodoRepository localRepository,
        HttpClient? httpClient = null,
        ILogger? logger = null,
        string? deviceCredential = null)
    {
        ArgumentNullException.ThrowIfNull(localRepository);
        _localRepository = localRepository;
        _httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        _ownsHttpClient = httpClient is null;
        _logger = logger;
        _deviceCredential = string.IsNullOrWhiteSpace(deviceCredential)
            ? LeaderPasscodeHasher.GenerateSessionToken()
            : deviceCredential.Trim();
    }

    public event EventHandler<SyncAppliedEventArgs>? SnapshotApplied;

    public event EventHandler<SyncConflictEventArgs>? SyncConflictDetected;

    public event EventHandler<string>? SyncError;

    public bool IsConnected { get; private set; }

    public string ConnectedHostUrl { get; private set; } = string.Empty;

    public string SessionToken { get; private set; } = string.Empty;

    public string DeviceCredential => _deviceCredential;

    public Guid ConnectedMemberId { get; private set; }

    public string ConnectedMemberName { get; private set; } = string.Empty;

    public IReadOnlyCollection<Guid> PendingPushTaskIds => _pendingPushTaskIds.Keys.ToArray();

    public void MarkLocalChangePending(Guid taskId)
    {
        if (taskId != Guid.Empty)
        {
            _pendingPushTaskIds[taskId] = 0;
        }
    }

    public async Task<SyncServerInfo> FetchHealthAsync(
        string hostUrl,
        string pairingCode,
        CancellationToken cancellationToken = default)
    {
        var normalizedUrl = NormalizeHostUrl(hostUrl);
        using var req = CreatePairingRequest(HttpMethod.Get, $"{normalizedUrl}/api/health", pairingCode);
        using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(resp, cancellationToken).ConfigureAwait(false);

        var body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize<SyncServerInfo>(body, JsonOptions)
            ?? throw new InvalidOperationException("主机返回了空的健康状态响应。");
    }

    public async Task<(SyncJoinResponse Joined, SyncAppliedEventArgs InitialSync)> JoinAndStartAsync(
        string hostUrl,
        string pairingCode,
        string memberName,
        IReadOnlyList<string> skills,
        TimeSpan? pollInterval = null,
        CancellationToken cancellationToken = default,
        string? deviceCredential = null)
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

        var normalizedUrl = NormalizeHostUrl(hostUrl);
        var joinPayload = JsonSerializer.Serialize(
            new SyncJoinRequest(memberName.Trim(), skills, _deviceCredential),
            JsonOptions);

        using var req = CreatePairingRequest(HttpMethod.Post, $"{normalizedUrl}/api/team/join", pairingCode);
        req.Content = new StringContent(joinPayload, Encoding.UTF8, "application/json");

        using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(resp, cancellationToken).ConfigureAwait(false);

        var body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var joined = JsonSerializer.Deserialize<SyncJoinResponse>(body, JsonOptions)
            ?? throw new InvalidOperationException("主机未返回有效的加入响应。");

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
            "Joined LAN Sync Host {Host} as Member={MemberName} ({MemberId})",
            ConnectedHostUrl,
            joined.MemberName,
            joined.MemberId);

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

            // Flush any previously queued offline/failed local edits before pulling remote snapshots.
            await FlushPendingPushesCoreAsync(hostUrl, sessionToken, cancellationToken).ConfigureAwait(false);

            var url = $"{hostUrl}/api/sync/snapshot?since={_lastRevision}";
            using var req = CreateMemberRequest(HttpMethod.Get, url, sessionToken);
            using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
            await EnsureSuccessAsync(resp, cancellationToken).ConfigureAwait(false);

            var body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var snapshot = JsonSerializer.Deserialize<SyncSnapshotResponse>(body, JsonOptions)
                ?? throw new InvalidOperationException("主机返回了空的同步快照。");

            if (snapshot.Unchanged)
            {
                return new SyncAppliedEventArgs(snapshot.Revision, 0, 0, []);
            }

            var membersToUpsert = snapshot.Members.Select(TeamSyncMapper.FromDto).ToList();
            var existingTasks = (await _localRepository.ListAllTasksAsync(cancellationToken).ConfigureAwait(false))
                .ToDictionary(t => t.Id);

            var remoteIds = new HashSet<Guid>();
            var tasksToUpsert = new List<TodoItem>();
            var taskIdsToDelete = new List<Guid>();
            var conflicts = new List<SyncConflictEventArgs>();
            var added = 0;
            var updated = 0;
            var newlyDelegatedTitles = new List<string>();

            foreach (var taskDto in snapshot.Tasks)
            {
                var remoteTask = TeamSyncMapper.FromDto(taskDto);
                remoteIds.Add(remoteTask.Id);

                if (!existingTasks.TryGetValue(remoteTask.Id, out var localTask))
                {
                    tasksToUpsert.Add(remoteTask);
                    added++;
                    if (remoteTask.IsDelegated)
                    {
                        newlyDelegatedTitles.Add(remoteTask.Title);
                    }

                    continue;
                }

                var hasPendingLocalPush = _pendingPushTaskIds.ContainsKey(remoteTask.Id);
                if (hasPendingLocalPush)
                {
                    if (remoteTask.UpdatedAt > localTask.UpdatedAt)
                    {
                        conflicts.Add(new SyncConflictEventArgs(
                            remoteTask.Id,
                            localTask.Title,
                            localTask.UpdatedAt,
                            remoteTask.UpdatedAt,
                            $"任务「{localTask.Title}」存在未推送的本地修改，已保留本地版本避免被远端覆盖。"));
                    }

                    // Preserve unpushed local edit; do not silently overwrite.
                    continue;
                }

                if (localTask.UpdatedAt > remoteTask.UpdatedAt)
                {
                    // Local copy is strictly newer than server snapshot: queue for push instead of overwriting.
                    _pendingPushTaskIds[localTask.Id] = 0;
                    continue;
                }

                if (remoteTask.UpdatedAt > localTask.UpdatedAt)
                {
                    tasksToUpsert.Add(remoteTask);
                    updated++;
                }
            }

            foreach (var local in existingTasks.Values)
            {
                if (local.AssigneeId == ConnectedMemberId && local.IsDelegated && !remoteIds.Contains(local.Id))
                {
                    if (_pendingPushTaskIds.ContainsKey(local.Id))
                    {
                        conflicts.Add(new SyncConflictEventArgs(
                            local.Id,
                            local.Title,
                            local.UpdatedAt,
                            DateTimeOffset.UtcNow,
                            $"任务「{local.Title}」在领导端已被移除，但本地仍有未同步修改，已暂留本地副本。"));
                        continue;
                    }

                    taskIdsToDelete.Add(local.Id);
                    updated++;
                }
            }

            // Apply all member upserts, task upserts, and task deletions atomically in a single SQLite transaction.
            await _localRepository
                .ApplySyncSnapshotAsync(membersToUpsert, tasksToUpsert, taskIdsToDelete, cancellationToken)
                .ConfigureAwait(false);

            _lastRevision = snapshot.Revision;

            foreach (var conflict in conflicts)
            {
                SyncConflictDetected?.Invoke(this, conflict);
            }

            var args = new SyncAppliedEventArgs(snapshot.Revision, added, updated, newlyDelegatedTitles);
            if (added > 0 || updated > 0)
            {
                SnapshotApplied?.Invoke(this, args);
            }

            return args;
        }
        finally
        {
            _pullLock.Release();
        }
    }

    public async Task<bool> PushTaskUpdateAsync(TodoItem updatedTask, CancellationToken cancellationToken = default)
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
            return await SendTaskUpdateCoreAsync(hostUrl, sessionToken, updatedTask, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException or IOException
                                   || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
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

    private async Task FlushPendingPushesCoreAsync(
        string hostUrl,
        string sessionToken,
        CancellationToken cancellationToken)
    {
        if (_pendingPushTaskIds.IsEmpty)
        {
            return;
        }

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
                var accepted = await SendTaskUpdateCoreAsync(hostUrl, sessionToken, localTask, cancellationToken)
                    .ConfigureAwait(false);
                if (accepted)
                {
                    _pendingPushTaskIds.TryRemove(taskId, out _);
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TimeoutException or IOException
                                       || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
            {
                // Transient transport error: keep queued for next poll cycle.
                _logger?.Debug(ex, "Deferred pending sync push for task {TaskId}", taskId);
                break;
            }
            catch (InvalidOperationException ex)
            {
                // Server rejected the update (400/403/401); surface conflict/error instead of looping silently.
                _logger?.Warning(ex, "Pending sync push rejected for task {TaskId}", taskId);
                SyncConflictDetected?.Invoke(this, new SyncConflictEventArgs(
                    localTask.Id,
                    localTask.Title,
                    localTask.UpdatedAt,
                    DateTimeOffset.UtcNow,
                    $"本地修改推送被主机拒绝：{ex.Message}"));
            }
        }
    }

    private async Task<bool> SendTaskUpdateCoreAsync(
        string hostUrl,
        string sessionToken,
        TodoItem updatedTask,
        CancellationToken cancellationToken)
    {
        var payload = new SyncTaskUpdateRequest(TeamSyncMapper.ToDto(updatedTask));
        var json = JsonSerializer.Serialize(payload, JsonOptions);

        using var req = CreateMemberRequest(HttpMethod.Post, $"{hostUrl}/api/sync/task-update", sessionToken);
        req.Content = new StringContent(json, Encoding.UTF8, "application/json");

        using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(resp, cancellationToken).ConfigureAwait(false);

        var body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var result = JsonSerializer.Deserialize<SyncTaskUpdateResponse>(body, JsonOptions);
        if (result is not { Accepted: true })
        {
            return false;
        }

        _pendingPushTaskIds.TryRemove(updatedTask.Id, out _);

        if (result.ServerUpdatedAt is { } serverUpdatedAt && serverUpdatedAt != updatedTask.UpdatedAt)
        {
            var aligned = TodoItem.Rehydrate(
                updatedTask.Id,
                updatedTask.Title,
                updatedTask.Notes,
                updatedTask.Status,
                updatedTask.Priority,
                updatedTask.DueDate,
                updatedTask.Tags,
                updatedTask.SubTasks,
                updatedTask.CreatedAt,
                serverUpdatedAt,
                updatedTask.CompletedAt,
                updatedTask.AssigneeId,
                updatedTask.AssigneeName,
                updatedTask.AssignedById,
                updatedTask.AssignedByName);
            await _localRepository.UpsertSnapshotAsync(aligned, cancellationToken).ConfigureAwait(false);
        }

        // Only an applied snapshot covers other assignments made before this acknowledgement.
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

    private static HttpRequestMessage CreatePairingRequest(HttpMethod method, string url, string pairingCode)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.Add(TeamSyncMapper.PairingCodeHeader, pairingCode.Trim());
        return req;
    }

    private static HttpRequestMessage CreateMemberRequest(HttpMethod method, string url, string memberToken)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.Add(TeamSyncMapper.MemberTokenHeader, memberToken.Trim());
        return req;
    }

    private static string NormalizeHostUrl(string hostUrl)
    {
        var trimmed = hostUrl.Trim().TrimEnd('/');
        if (!trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            && !trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = "http://" + trimmed;
        }

        return trimmed;
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var errEl) && errEl.ValueKind == JsonValueKind.String)
            {
                throw new InvalidOperationException(errEl.GetString() ?? $"HTTP {(int)response.StatusCode}");
            }
        }
        catch (JsonException)
        {
            // Fallback to raw HTTP error.
        }

        throw new InvalidOperationException($"主机返回 HTTP {(int)response.StatusCode} ({response.ReasonPhrase})。");
    }
}
