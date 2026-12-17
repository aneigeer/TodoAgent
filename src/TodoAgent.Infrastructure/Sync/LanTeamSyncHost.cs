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
/// Embedded zero-admin HTTP/1.1 JSON sync host built on <see cref="TcpListener"/> (binds all interfaces
/// without requiring Windows Administrator URL ACLs). Allows a Leader instance to dispatch tasks live to
/// subordinate windows on the same PC (127.0.0.1) or other machines on the same LAN (192.168.x.x).
/// </summary>
public sealed class LanTeamSyncHost : IDisposable
{
    private const int MaxRequestBytes = 2 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly ITodoRepository _repository;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger? _logger;
    private readonly object _sync = new();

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
            _acceptLoop = Task.Run(() => AcceptLoopAsync(_listener, _loopCts.Token));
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

                if (!IsPairingCodeValid(request.Headers))
                {
                    await WriteJsonResponseAsync(
                        stream,
                        401,
                        "Unauthorized",
                        new { error = "配对码无效，请核对领导端显示的 6 位配对码。" },
                        cancellationToken).ConfigureAwait(false);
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
        if (req.Method == "GET" && req.Path.Equals("/api/health", StringComparison.OrdinalIgnoreCase))
        {
            var members = await _repository.ListTeamMembersAsync(activeOnly: true, cancellationToken).ConfigureAwait(false);
            var leader = members.FirstOrDefault(m => m.IsLeader)?.Name ?? "领导端";
            var info = new SyncServerInfo(leader, members.Count, CurrentRevision, "1.0");
            await WriteJsonResponseAsync(stream, 200, "OK", info, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (req.Method == "GET" && req.Path.Equals("/api/team/members", StringComparison.OrdinalIgnoreCase))
        {
            var members = await _repository.ListTeamMembersAsync(activeOnly: true, cancellationToken).ConfigureAwait(false);
            var dtos = members.Select(TeamSyncMapper.ToDto).ToList();
            await WriteJsonResponseAsync(stream, 200, "OK", dtos, cancellationToken).ConfigureAwait(false);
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

            Guid? filterMemberId = null;
            if (req.Query.TryGetValue("memberId", out var memberText)
                && Guid.TryParse(memberText, out var parsedMemberId)
                && parsedMemberId != Guid.Empty)
            {
                filterMemberId = parsedMemberId;
            }

            var members = await _repository.ListTeamMembersAsync(activeOnly: true, cancellationToken).ConfigureAwait(false);
            var allTasks = await _repository.ListAllTasksAsync(cancellationToken).ConfigureAwait(false);

            var filteredTasks = filterMemberId is { } mid
                ? allTasks.Where(t => t.AssigneeId == mid).ToList()
                : allTasks.ToList();

            var snapshot = new SyncSnapshotResponse(
                Revision: currentRev,
                Unchanged: false,
                Members: members.Select(TeamSyncMapper.ToDto).ToList(),
                Tasks: filteredTasks.Select(TeamSyncMapper.ToDto).ToList());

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

            if (updateReq?.Task is null || updateReq.ActorMemberId == Guid.Empty)
            {
                await WriteJsonResponseAsync(stream, 400, "Bad Request", new { error = "Missing task or actorMemberId." }, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            var actor = await _repository.GetTeamMemberByIdAsync(updateReq.ActorMemberId, cancellationToken).ConfigureAwait(false);
            if (actor is null)
            {
                await WriteJsonResponseAsync(stream, 403, "Forbidden", new { error = "未知的团队成员身份。" }, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            var incoming = TeamSyncMapper.FromDto(updateReq.Task);
            var existing = await _repository.GetByIdAsync(incoming.Id, cancellationToken).ConfigureAwait(false);

            if (existing is null)
            {
                // Subordinate can create personal tasks assigned to themselves.
                if (!actor.IsLeader && incoming.AssigneeId != actor.Id)
                {
                    await WriteJsonResponseAsync(stream, 403, "Forbidden", new { error = "下属只能创建指派给自己的任务。" }, cancellationToken)
                        .ConfigureAwait(false);
                    return;
                }

                await _repository.UpsertSnapshotAsync(incoming, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                // Role guardrail: subordinate can only update tasks assigned to themselves,
                // and cannot erase/change leader delegation metadata.
                if (!actor.IsLeader && existing.AssigneeId != actor.Id)
                {
                    await WriteJsonResponseAsync(stream, 403, "Forbidden", new { error = "只能更新指派给自己的任务。" }, cancellationToken)
                        .ConfigureAwait(false);
                    return;
                }

                var sanitized = actor.IsLeader
                    ? incoming
                    : TodoItem.Rehydrate(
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
                new RemoteTaskUpdatedEventArgs(actor.Id, actor.Name, incoming.Id, incoming.Title, incoming.Status));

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
