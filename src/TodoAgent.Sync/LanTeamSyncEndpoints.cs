using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using TodoAgent.Domain.Abstractions;
using TodoAgent.Domain.Models;
using TodoAgent.Domain.Team;
using TodoAgent.Domain.Validation;

namespace TodoAgent.Infrastructure.Sync;

/// <summary>
/// HTTP endpoint handlers for <see cref="LanTeamSyncHost"/>.
/// </summary>
internal sealed class LanTeamSyncEndpoints
{
    private const int MinDeviceCredentialLength = 16;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly LanTeamSyncHost _host;
    private readonly ITodoRepository _repository;
    private readonly ITeamSyncSessionStore? _sessionStore;
    private readonly LanTeamAccess _access;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _sessionTtl;

    public LanTeamSyncEndpoints(
        LanTeamSyncHost host,
        ITodoRepository repository,
        ITeamSyncSessionStore? sessionStore,
        LanTeamAccess access,
        TimeProvider timeProvider,
        TimeSpan sessionTtl)
    {
        _host = host;
        _repository = repository;
        _sessionStore = sessionStore;
        _access = access;
        _timeProvider = timeProvider;
        _sessionTtl = sessionTtl;
    }

    public void Map(WebApplication app)
    {
        app.MapGet("/api/health", HandleHealthAsync);
        app.MapPost("/api/team/join", HandleJoinAsync);
        app.MapGet("/api/sync/snapshot", HandleSnapshotAsync);
        app.MapPost("/api/sync/task-update", HandleTaskUpdateAsync);
    }

    private async Task HandleHealthAsync(HttpContext context)
    {
        if (!await CheckPairingAsync(context, "配对码无效，请核对领导端显示的 6 位配对码。").ConfigureAwait(false))
        {
            return;
        }

        var members = await _repository.ListTeamMembersAsync(activeOnly: true, context.RequestAborted).ConfigureAwait(false);
        var leader = members.FirstOrDefault(m => m.IsLeader)?.Name ?? "领导端";
        var revision = await _host.GetGlobalRevisionAsync(context.RequestAborted).ConfigureAwait(false);
        await WriteJsonAsync(context, StatusCodes.Status200OK, new SyncServerInfo(leader, members.Count, revision, "3.0-tls"))
            .ConfigureAwait(false);
    }

    private async Task HandleJoinAsync(HttpContext context)
    {
        if (!await CheckPairingAsync(context, "配对码无效，无法加入团队。").ConfigureAwait(false))
        {
            return;
        }

        var (ok, joinReq) = await TryReadJsonAsync<SyncJoinRequest>(context).ConfigureAwait(false);
        if (!ok)
        {
            return;
        }

        if (joinReq is null || string.IsNullOrWhiteSpace(joinReq.MemberName))
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "请填写你的姓名后再加入团队。").ConfigureAwait(false);
            return;
        }

        if (string.IsNullOrWhiteSpace(joinReq.DeviceCredential)
            || joinReq.DeviceCredential.Trim().Length < MinDeviceCredentialLength)
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "缺少有效的设备绑定凭证，无法加入团队。").ConfigureAwait(false);
            return;
        }

        var now = _timeProvider.GetUtcNow();
        var deviceHash = TeamSyncMapper.ComputeCredentialHash(joinReq.DeviceCredential);
        var sessionToken = LeaderPasscodeHasher.GenerateSessionToken();
        var sessionTokenHash = TeamSyncMapper.ComputeCredentialHash(sessionToken);

        AtomicJoinResult joinResult;
        try
        {
            joinResult = await _access.AtomicJoinAsync(
                joinReq.MemberName.Trim(),
                joinReq.Skills ?? [],
                deviceHash,
                sessionTokenHash,
                now,
                now + _sessionTtl,
                context.RequestAborted).ConfigureAwait(false);
        }
        catch (DomainException ex)
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, ex.Message).ConfigureAwait(false);
            return;
        }

        if (joinResult.Outcome == AtomicJoinOutcome.LeaderImpersonationBlocked)
        {
            await WriteErrorAsync(context, StatusCodes.Status403Forbidden, "该姓名为团队领导账号，外部设备不可通过下属配对码冒充领导身份。").ConfigureAwait(false);
            return;
        }

        if (joinResult.Outcome == AtomicJoinOutcome.BoundToAnotherDevice || joinResult.Member is null)
        {
            await WriteErrorAsync(context, StatusCodes.Status403Forbidden, "该成员身份已绑定其他设备，禁止同名接管；如需更换设备，请由领导端重置绑定。").ConfigureAwait(false);
            return;
        }

        var member = joinResult.Member;
        var nextRev = await _host.RecordMemberChangeRevisionAsync(member.Id, isRosterChange: true, context.RequestAborted).ConfigureAwait(false);
        _host.SchedulePostResponseEvent(context, () => _host.RaiseMemberJoined(member.Id, member.Name), "RemoteMemberJoined");

        await WriteJsonAsync(
            context,
            StatusCodes.Status200OK,
            new SyncJoinResponse(member.Id, member.Name, sessionToken, joinResult.LeaderName, nextRev)).ConfigureAwait(false);
    }

    private async Task HandleSnapshotAsync(HttpContext context)
    {
        var authenticatedMember = await AuthenticateMemberAsync(context).ConfigureAwait(false);
        if (authenticatedMember is null)
        {
            return;
        }

        var memberRev = await _host.GetEffectiveMemberRevisionAsync(authenticatedMember.Id, context.RequestAborted).ConfigureAwait(false);
        if (context.Request.Query.TryGetValue("since", out var sinceValues)
            && long.TryParse(sinceValues.FirstOrDefault(), out var sinceRev)
            && sinceRev > 0
            && sinceRev == memberRev)
        {
            await WriteJsonAsync(context, StatusCodes.Status200OK, new SyncSnapshotResponse(memberRev, Unchanged: true, [], [])).ConfigureAwait(false);
            return;
        }

        var members = await _repository.ListTeamMembersAsync(activeOnly: true, context.RequestAborted).ConfigureAwait(false);
        var scopedTasks = await _repository.ListTasksByAssigneeAsync(authenticatedMember.Id, context.RequestAborted).ConfigureAwait(false);
        var snapshot = new SyncSnapshotResponse(
            Revision: memberRev,
            Unchanged: false,
            Members: members.Select(TeamSyncMapper.ToDto).ToList(),
            Tasks: scopedTasks.Select(TeamSyncMapper.ToDto).ToList());

        await WriteJsonAsync(context, StatusCodes.Status200OK, snapshot).ConfigureAwait(false);
    }

    private async Task HandleTaskUpdateAsync(HttpContext context)
    {
        var authenticatedMember = await AuthenticateMemberAsync(context).ConfigureAwait(false);
        if (authenticatedMember is null)
        {
            return;
        }

        var (ok, updateReq) = await TryReadJsonAsync<SyncTaskUpdateRequest>(context).ConfigureAwait(false);
        if (!ok)
        {
            return;
        }

        if (updateReq?.Task is null)
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "Missing task payload.").ConfigureAwait(false);
            return;
        }

        if (!Enum.IsDefined(updateReq.Task.Status))
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, $"非法的任务状态值：{(int)updateReq.Task.Status}。").ConfigureAwait(false);
            return;
        }

        if (!Enum.IsDefined(updateReq.Task.Priority))
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, $"非法的任务优先级值：{(int)updateReq.Task.Priority}。").ConfigureAwait(false);
            return;
        }

        TodoItem incoming;
        try
        {
            incoming = TeamSyncMapper.FromDto(updateReq.Task);
        }
        catch (DomainException ex)
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, ex.Message).ConfigureAwait(false);
            return;
        }

        var serverNow = _timeProvider.GetUtcNow();
        TodoItem updatedItem;
        try
        {
            var updateResult = _sessionStore is null
                ? await UpdateWithoutSessionStoreAsync(authenticatedMember, incoming, updateReq.ExpectedUpdatedAt, serverNow, context.RequestAborted).ConfigureAwait(false)
                : await _sessionStore.AtomicUpdateTaskAsync(authenticatedMember.Id, authenticatedMember.Name, incoming, updateReq.ExpectedUpdatedAt, serverNow, context.RequestAborted).ConfigureAwait(false);

            if (updateResult.Outcome == AtomicTaskUpdateOutcome.Forbidden)
            {
                await WriteErrorAsync(context, StatusCodes.Status403Forbidden, updateResult.ErrorMessage ?? "只能更新指派给自己的任务。").ConfigureAwait(false);
                return;
            }

            if (updateResult.Outcome == AtomicTaskUpdateOutcome.QuotaExceeded)
            {
                await WriteErrorAsync(context, StatusCodes.Status429TooManyRequests, $"成员端已达到 {TeamSyncLimits.MaxMemberCreatedTasks} 条自建任务上限。").ConfigureAwait(false);
                return;
            }

            if (updateResult.Outcome == AtomicTaskUpdateOutcome.Conflict)
            {
                await WriteJsonAsync(context, StatusCodes.Status409Conflict, new
                {
                    error = updateResult.ErrorMessage ?? "任务已在服务端被更新，请先同步最新快照后再提交修改。",
                    serverUpdatedAt = updateResult.ServerUpdatedAt,
                }).ConfigureAwait(false);
                return;
            }

            updatedItem = updateResult.Task!;
        }
        catch (DomainException ex)
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, ex.Message).ConfigureAwait(false);
            return;
        }

        var nextRev = await _host.RecordMemberChangeRevisionAsync(authenticatedMember.Id, isRosterChange: false, context.RequestAborted).ConfigureAwait(false);
        var updatedCopy = updatedItem;
        _host.SchedulePostResponseEvent(
            context,
            () => _host.RaiseTaskUpdated(authenticatedMember.Id, authenticatedMember.Name, updatedCopy),
            "RemoteTaskUpdated");

        await WriteJsonAsync(
            context,
            StatusCodes.Status200OK,
            new SyncTaskUpdateResponse(true, nextRev, "已同步到领导端", updatedCopy.UpdatedAt)).ConfigureAwait(false);
    }

    private async Task<AtomicTaskUpdateResult> UpdateWithoutSessionStoreAsync(
        TeamMember member, TodoItem incoming, DateTimeOffset? expectedUpdatedAt, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var current = await _repository.GetByIdAsync(incoming.Id, cancellationToken).ConfigureAwait(false);
        if (current is null)
        {
            var tasks = await _repository.ListTasksByAssigneeAsync(member.Id, cancellationToken).ConfigureAwait(false);
            if (tasks.Count(task => task.AssignedById is null) >= TeamSyncLimits.MaxMemberCreatedTasks)
            {
                return new(AtomicTaskUpdateOutcome.QuotaExceeded, null);
            }
        }

        var result = MemberTaskUpdate.Resolve(current, incoming, member.Id, member.Name, expectedUpdatedAt, now);
        if (result.Task is { } updated)
        {
            await _repository.UpsertSnapshotAsync(updated, cancellationToken).ConfigureAwait(false);
        }

        return result;
    }

    private async Task<bool> CheckPairingAsync(HttpContext context, string invalidCodeMessage)
    {
        var remoteIp = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var result = _access.CheckPairing(context.Request.Headers, remoteIp);
        if (result == LanTeamAccess.PairingCheckResult.Valid)
        {
            return true;
        }

        var locked = result == LanTeamAccess.PairingCheckResult.LockedOut;
        await WriteErrorAsync(
            context,
            locked ? StatusCodes.Status429TooManyRequests : StatusCodes.Status401Unauthorized,
            locked ? "配对码错误次数过多，已触发临时限流，请稍后再试。" : invalidCodeMessage).ConfigureAwait(false);
        return false;
    }

    private async Task<TeamMember?> AuthenticateMemberAsync(HttpContext context)
    {
        var member = await _access.AuthenticateMemberTokenAsync(context.Request.Headers, context.RequestAborted).ConfigureAwait(false);
        if (member is null)
        {
            await WriteErrorAsync(context, StatusCodes.Status401Unauthorized, "成员会话凭证无效或已过期，请重新加入团队。").ConfigureAwait(false);
        }

        return member;
    }

    private static async Task<(bool Ok, T? Value)> TryReadJsonAsync<T>(HttpContext context)
    {
        try
        {
            var value = await JsonSerializer.DeserializeAsync<T>(context.Request.Body, JsonOptions, context.RequestAborted).ConfigureAwait(false);
            return (true, value);
        }
        catch (JsonException)
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "Invalid JSON payload.").ConfigureAwait(false);
            return (false, default);
        }
    }

    private static Task WriteErrorAsync(HttpContext context, int statusCode, string error) =>
        WriteJsonAsync(context, statusCode, new { error });

    private static Task WriteJsonAsync<T>(HttpContext context, int statusCode, T payload)
    {
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "application/json; charset=utf-8";
        return JsonSerializer.SerializeAsync(context.Response.Body, payload, JsonOptions, context.RequestAborted);
    }
}
