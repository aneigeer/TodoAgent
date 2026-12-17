using System.Text;
using System.Text.Json;
using Serilog;
using TodoAgent.Domain.Abstractions;
using TodoAgent.Domain.Models;

namespace TodoAgent.Infrastructure.Sync;

/// <summary>
/// Connects a subordinate desktop instance to a Leader's <see cref="LanTeamSyncHost"/> over loopback or LAN.
/// Registers the user's real name &amp; skills via POST /api/team/join to receive a server-issued per-member session token.
/// </summary>
public sealed class LanTeamSyncClient : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly ITodoRepository _localRepository;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly ILogger? _logger;

    private CancellationTokenSource? _pollCts;
    private long _lastRevision;

    public LanTeamSyncClient(
        ITodoRepository localRepository,
        HttpClient? httpClient = null,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(localRepository);
        _localRepository = localRepository;
        _httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        _ownsHttpClient = httpClient is null;
        _logger = logger;
    }

    public event EventHandler<SyncAppliedEventArgs>? SnapshotApplied;

    public event EventHandler<string>? SyncError;

    public bool IsConnected { get; private set; }

    public string ConnectedHostUrl { get; private set; } = string.Empty;

    public string SessionToken { get; private set; } = string.Empty;

    public Guid ConnectedMemberId { get; private set; }

    public string ConnectedMemberName { get; private set; } = string.Empty;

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
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(memberName))
        {
            throw new ArgumentException("请填写你的姓名。", nameof(memberName));
        }

        Disconnect();

        var normalizedUrl = NormalizeHostUrl(hostUrl);
        var joinPayload = JsonSerializer.Serialize(new SyncJoinRequest(memberName.Trim(), skills), JsonOptions);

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
        _ = Task.Run(() => PollLoopAsync(interval, _pollCts.Token), CancellationToken.None);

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
        if (string.IsNullOrWhiteSpace(ConnectedHostUrl) || string.IsNullOrWhiteSpace(SessionToken))
        {
            return new SyncAppliedEventArgs(_lastRevision, 0, 0, []);
        }

        var url = $"{ConnectedHostUrl}/api/sync/snapshot?since={_lastRevision}";
        using var req = CreateMemberRequest(HttpMethod.Get, url, SessionToken);
        using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(resp, cancellationToken).ConfigureAwait(false);

        var body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var snapshot = JsonSerializer.Deserialize<SyncSnapshotResponse>(body, JsonOptions)
            ?? throw new InvalidOperationException("主机返回了空的同步快照。");

        if (snapshot.Unchanged)
        {
            return new SyncAppliedEventArgs(snapshot.Revision, 0, 0, []);
        }

        foreach (var memberDto in snapshot.Members)
        {
            await _localRepository.UpsertTeamMemberAsync(TeamSyncMapper.FromDto(memberDto), cancellationToken)
                .ConfigureAwait(false);
        }

        var existingTasks = (await _localRepository.ListAllTasksAsync(cancellationToken).ConfigureAwait(false))
            .ToDictionary(t => t.Id);

        var remoteIds = new HashSet<Guid>();
        var added = 0;
        var updated = 0;
        var newlyDelegatedTitles = new List<string>();

        foreach (var taskDto in snapshot.Tasks)
        {
            var remoteTask = TeamSyncMapper.FromDto(taskDto);
            remoteIds.Add(remoteTask.Id);

            if (!existingTasks.TryGetValue(remoteTask.Id, out var localTask))
            {
                await _localRepository.UpsertSnapshotAsync(remoteTask, cancellationToken).ConfigureAwait(false);
                added++;
                if (remoteTask.IsDelegated)
                {
                    newlyDelegatedTitles.Add(remoteTask.Title);
                }
            }
            else if (remoteTask.UpdatedAt != localTask.UpdatedAt
                     || remoteTask.Status != localTask.Status
                     || remoteTask.SubTasks.Count != localTask.SubTasks.Count)
            {
                await _localRepository.UpsertSnapshotAsync(remoteTask, cancellationToken).ConfigureAwait(false);
                updated++;
            }
        }

        foreach (var local in existingTasks.Values)
        {
            if (local.AssigneeId == ConnectedMemberId && local.IsDelegated && !remoteIds.Contains(local.Id))
            {
                await _localRepository.DeleteAsync(local.Id, cancellationToken).ConfigureAwait(false);
                updated++;
            }
        }

        _lastRevision = snapshot.Revision;
        var args = new SyncAppliedEventArgs(snapshot.Revision, added, updated, newlyDelegatedTitles);
        if (added > 0 || updated > 0)
        {
            SnapshotApplied?.Invoke(this, args);
        }

        return args;
    }

    public async Task<bool> PushTaskUpdateAsync(TodoItem updatedTask, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(updatedTask);
        if (!IsConnected || string.IsNullOrWhiteSpace(SessionToken))
        {
            return false;
        }

        var payload = new SyncTaskUpdateRequest(TeamSyncMapper.ToDto(updatedTask));
        var json = JsonSerializer.Serialize(payload, JsonOptions);

        using var req = CreateMemberRequest(HttpMethod.Post, $"{ConnectedHostUrl}/api/sync/task-update", SessionToken);
        req.Content = new StringContent(json, Encoding.UTF8, "application/json");

        using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(resp, cancellationToken).ConfigureAwait(false);

        var body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var result = JsonSerializer.Deserialize<SyncTaskUpdateResponse>(body, JsonOptions);
        if (result is { Accepted: true })
        {
            _lastRevision = Math.Max(_lastRevision, result.Revision);
            return true;
        }

        return false;
    }

    public void Dispose()
    {
        Disconnect();
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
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
            // Non-JSON error body.
        }

        throw new HttpRequestException($"同步主机返回 HTTP {(int)response.StatusCode} ({response.ReasonPhrase})");
    }
}
