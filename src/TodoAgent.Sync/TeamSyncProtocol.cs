using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using TodoAgent.Domain.Models;
using TodoAgent.Domain.Team;

namespace TodoAgent.Infrastructure.Sync;

public sealed record SyncServerInfo(
    string LeaderName,
    int MemberCount,
    long Revision,
    string Version);

public sealed record SyncTeamMemberDto(
    Guid Id,
    string Name,
    TeamRole Role,
    IReadOnlyList<string> Skills,
    bool IsActive,
    DateTimeOffset CreatedAt);

public sealed record SyncJoinRequest(
    string MemberName,
    IReadOnlyList<string> Skills,
    string? DeviceCredential = null);

public sealed record SyncJoinResponse(
    Guid MemberId,
    string MemberName,
    string SessionToken,
    string LeaderName,
    long Revision);

public sealed record SyncSubTaskDto(
    Guid Id,
    string Title,
    bool IsCompleted,
    int SortOrder);

public sealed record SyncTaskDto(
    Guid Id,
    string Title,
    string Notes,
    TodoStatus Status,
    TodoPriority Priority,
    string? DueDate,
    IReadOnlyList<string> Tags,
    IReadOnlyList<SyncSubTaskDto> SubTasks,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? CompletedAt,
    Guid? AssigneeId,
    string? AssigneeName,
    Guid? AssignedById,
    string? AssignedByName,
    bool SequentialChecklist = false);

public sealed record SyncSnapshotResponse(
    long Revision,
    bool Unchanged,
    IReadOnlyList<SyncTeamMemberDto> Members,
    IReadOnlyList<SyncTaskDto> Tasks);

public sealed record SyncTaskUpdateRequest(
    SyncTaskDto Task,
    DateTimeOffset? ExpectedUpdatedAt = null);

public sealed record SyncTaskUpdateResponse(
    bool Accepted,
    long Revision,
    string? Message,
    DateTimeOffset? ServerUpdatedAt = null);

public sealed record SyncConflictEventArgs(
    Guid TaskId,
    string TaskTitle,
    DateTimeOffset LocalUpdatedAt,
    DateTimeOffset RemoteUpdatedAt,
    string Message);

public sealed record RemoteTaskUpdatedEventArgs(
    Guid ActorMemberId,
    string ActorName,
    Guid TaskId,
    string TaskTitle,
    TodoStatus Status);

public sealed record RemoteMemberJoinedEventArgs(
    Guid MemberId,
    string MemberName);

public sealed record SyncAppliedEventArgs(
    long Revision,
    int AddedCount,
    int UpdatedCount,
    IReadOnlyList<string> NewlyDelegatedTitles);

public static class TeamSyncMapper
{
    public const string PairingCodeHeader = "X-TodoAgent-Pairing-Code";
    public const string MemberTokenHeader = "X-TodoAgent-Member-Token";

    public static string ComputeCredentialHash(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value.Trim());
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    public static SyncTeamMemberDto ToDto(TeamMember member) => new(
        member.Id,
        member.Name,
        member.Role,
        [.. member.Skills],
        member.IsActive,
        member.CreatedAt);

    public static TeamMember FromDto(SyncTeamMemberDto dto) => TeamMember.Rehydrate(
        dto.Id,
        dto.Name,
        dto.Role,
        dto.Skills,
        dto.IsActive,
        dto.CreatedAt);

    public static SyncTaskDto ToDto(TodoItem item) => new(
        item.Id,
        item.Title,
        item.Notes,
        item.Status,
        item.Priority,
        item.DueDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        [.. item.Tags],
        item.SubTasks.Select(s => new SyncSubTaskDto(s.Id, s.Title, s.IsCompleted, s.SortOrder)).ToList(),
        item.CreatedAt,
        item.UpdatedAt,
        item.CompletedAt,
        item.AssigneeId,
        item.AssigneeName,
        item.AssignedById,
        item.AssignedByName,
        item.SequentialChecklist);

    public static TodoItem FromDto(SyncTaskDto dto)
    {
        DateOnly? dueDate = null;
        if (!string.IsNullOrWhiteSpace(dto.DueDate)
            && DateOnly.TryParseExact(dto.DueDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        {
            dueDate = parsed;
        }

        var subTasks = dto.SubTasks
            .Select(s => SubTaskItem.Rehydrate(s.Id, s.Title, s.IsCompleted, s.SortOrder))
            .ToList();

        return TodoItem.Rehydrate(
            dto.Id,
            dto.Title,
            dto.Notes,
            dto.Status,
            dto.Priority,
            dueDate,
            dto.Tags,
            subTasks,
            dto.CreatedAt,
            dto.UpdatedAt,
            dto.CompletedAt,
            dto.AssigneeId,
            dto.AssigneeName,
            dto.AssignedById,
            dto.AssignedByName,
            dto.SequentialChecklist);
    }
}

public static class LanNetworkHelper
{
    public static string GeneratePairingCode()
    {
        var value = RandomNumberGenerator.GetInt32(100_000, 1_000_000);
        return value.ToString(CultureInfo.InvariantCulture);
    }

    public static IReadOnlyList<IPAddress> GetBindableIpAddresses()
    {
        var ips = new List<IPAddress> { IPAddress.Loopback };

        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up
                    || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }

                foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily == AddressFamily.InterNetwork
                        && !IPAddress.IsLoopback(unicast.Address)
                        && !ips.Contains(unicast.Address))
                    {
                        ips.Add(unicast.Address);
                    }
                }
            }
        }
        catch (NetworkInformationException)
        {
            // Keep loopback IP when network enumeration is unavailable.
        }

        return ips;
    }

    public static IReadOnlyList<string> GetBindableUrls(int port) =>
        GetBindableIpAddresses()
            .Select(ip => $"https://{ip}:{port}")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
}
