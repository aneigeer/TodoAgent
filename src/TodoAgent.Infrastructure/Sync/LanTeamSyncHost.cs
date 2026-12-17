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
/// Enforces strict credential separation:
/// - Pairing code only authorizes joining as a non-Leader <see cref="TeamRole.Member"/> via POST /api/team/join.
/// - Joining issues a random 256-bit per-member session token stored server-side.
/// - Snapshot &amp; update endpoints derive caller identity exclusively from the server-issued token (anti-spoofing).
/// </summary>
public sealed class LanTeamSyncHost : IDisposable
{
    private const int MaxRequestBytes = 2 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly ITodoRepository _repository;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger? _logger;
    private readonly object _sync = new();
    private readonly ConcurrentDictionary<string, Guid> _sessionTokens = new(StringComparer.Ordinal);

    private TcpListener? _listener;
    private CancellationTokenSource? _loopCts;
    private Task? _acceptLoop;
    private long _revision = 1;
    private string _pairingCode = string.Empty;

    public LanTeamSyncHost(
        ITodoRepository repository,
        TimeProvider? timeProvider = null,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(repository);
        _repository = repository;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger;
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
            _sessionTokens.Clear();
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

    public void Dispose()
    {
        Stop();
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

            _ = Task.Run(() => HandleClientAsync(client, cancellationToken), CancellationToken.None);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken cancellationToken)
    {
        using (client)
        {
            client.ReceiveTimeout = 10_000;
            client.SendTimeout = 10_000;

            try
            {
                await using var stream = client.GetStream();
                var request = await ReadHttpRequestAsync(stream, cancellationToken).ConfigureAwait(false);
                if (request is null)
                {
                    return;
                }

                await RouteRequestAsync(stream, request, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
            {
                // Client disconnected normally or timed out.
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
        CancellationToken cancellationToken)
    {
        // 1. Pairing-code gated endpoints: health & subordinate self-registration.
        if (req.Method == "GET" && req.Path.Equals("/api/health", StringComparison.OrdinalIgnoreCase))
        {
            if (!IsPairingCodeValid(req.Headers))
            {
                await WriteUnauthorizedAsync(stream, "配对码无效，请核对领导端显示的 6 位配对码。", cancellationToken).ConfigureAwait(false);
                return;
            }

            var members = await _repository.ListTeamMembersAsync(activeOnly: true, cancellationToken).ConfigureAwait(false);
            var leader = members.FirstOrDefault(m => m.IsLeader)?.Name ?? "领导端";
            var info = new SyncServerInfo(leader, members.Count, CurrentRevision, "2.0");
            await WriteJsonResponseAsync(stream, 200, "OK", info, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (req.Method == "POST" && req.Path.Equals("/api/team/join", StringComparison.OrdinalIgnoreCase))
        {
            if (!IsPairingCodeValid(req.Headers))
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

            var requestedName = joinReq.MemberName.Trim();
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

            var sessionToken = LeaderPasscodeHasher.GenerateSessionToken();
            _sessionTokens[sessionToken] = member.Id;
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

        // 2. Member-token gated endpoints: caller identity comes EXCLUSIVELY from server-issued session token.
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

            var incoming = TeamSyncMapper.FromDto(updateReq.Task);
            var existing = await _repository.GetByIdAsync(incoming.Id, cancellationToken).ConfigureAwait(false);

            if (existing is null)
            {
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
                    _timeProvider.GetUtcNow(),
                    incoming.Status == TodoStatus.Completed ? _timeProvider.GetUtcNow() : null,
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
                    _timeProvider.GetUtcNow(),
                    incoming.Status == TodoStatus.Completed ? _timeProvider.GetUtcNow() : null,
                    existing.AssigneeId,
                    existing.AssigneeName,
                    existing.AssignedById,
                    existing.AssignedByName);

                await _repository.UpsertSnapshotAsync(sanitized, cancellationToken).ConfigureAwait(false);
                incoming = sanitized;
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
                new SyncTaskUpdateResponse(true, nextRev, "已同步到领导端"),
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

        if (!_sessionTokens.TryGetValue(token.Trim(), out var memberId))
        {
            return null;
        }

        var member = await _repository.GetTeamMemberByIdAsync(memberId, cancellationToken).ConfigureAwait(false);
        return member is { IsActive: true, IsLeader: false } ? member : null;
    }

    private bool IsPairingCodeValid(Dictionary<string, string> headers)
    {
        if (!headers.TryGetValue(TeamSyncMapper.PairingCodeHeader, out var provided) || string.IsNullOrEmpty(provided))
        {
            return false;
        }

        var expectedBytes = Encoding.UTF8.GetBytes(_pairingCode);
        var actualBytes = Encoding.UTF8.GetBytes(provided.Trim());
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
            _ = int.TryParse(lenText, out contentLength);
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
                break;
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
        var header = $"HTTP/1.1 {statusCode} {reasonPhrase}\r\n" +
                     "Content-Type: application/json; charset=utf-8\r\n" +
                     $"Content-Length: {jsonBytes.Length}\r\n" +
                     "Connection: close\r\n\r\n";

        var headerBytes = Encoding.ASCII.GetBytes(header);
        await stream.WriteAsync(headerBytes, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(jsonBytes, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private sealed record ParsedHttpRequest(
        string Method,
        string Path,
        Dictionary<string, string> Query,
        Dictionary<string, string> Headers,
        string Body);
}
