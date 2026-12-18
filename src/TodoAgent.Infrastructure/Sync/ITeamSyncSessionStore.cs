using TodoAgent.Domain.Models;
using TodoAgent.Domain.Team;

namespace TodoAgent.Infrastructure.Sync;

public sealed record TeamSyncSessionRecord(
    Guid MemberId,
    string DeviceCredentialHash,
    string SessionTokenHash,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? ExpiresAt = null);

public enum AtomicJoinOutcome
{
    Succeeded = 0,
    LeaderImpersonationBlocked = 1,
    BoundToAnotherDevice = 2,
}

public sealed record AtomicJoinResult(
    AtomicJoinOutcome Outcome,
    TeamMember? Member,
    string LeaderName);

public enum AtomicTaskUpdateOutcome
{
    Succeeded = 0,
    Forbidden = 1,
    Conflict = 2,
    QuotaExceeded = 3,
}

public sealed record AtomicTaskUpdateResult(
    AtomicTaskUpdateOutcome Outcome,
    TodoItem? Task,
    DateTimeOffset? ServerUpdatedAt = null,
    string? ErrorMessage = null);

/// <summary>
/// Persists device-credential bindings, TTL-bounded session tokens, atomic join/update transactions,
/// and durable monotonic sync revisions for LAN sync so identity binding, optimistic concurrency,
/// and revisions survive Leader host restarts without TOCTOU races.
/// </summary>
public interface ITeamSyncSessionStore
{
    Task<TeamSyncSessionRecord?> GetSessionByMemberIdAsync(
        Guid memberId,
        CancellationToken cancellationToken = default);

    Task<TeamSyncSessionRecord?> GetSessionByTokenHashAsync(
        string sessionTokenHash,
        CancellationToken cancellationToken = default);

    Task UpsertSessionAsync(
        TeamSyncSessionRecord session,
        CancellationToken cancellationToken = default);

    Task DeleteSessionByMemberIdAsync(
        Guid memberId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically checks leader impersonation and device binding, upserts the subordinate member,
    /// and rotates their persisted session token inside a single BEGIN IMMEDIATE SQLite transaction.
    /// </summary>
    Task<AtomicJoinResult> AtomicJoinSubordinateAsync(
        string requestedName,
        IReadOnlyList<string> skills,
        string deviceCredentialHash,
        string sessionTokenHash,
        DateTimeOffset now,
        DateTimeOffset expiresAt,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically reads the current task, validates assignee ownership, checks <paramref name="expectedUpdatedAt"/>,
    /// validates status transitions, and writes the server-timestamped update inside one BEGIN IMMEDIATE transaction.
    /// Eliminates TOCTOU lost updates under concurrent writes.
    /// </summary>
    Task<AtomicTaskUpdateResult> AtomicUpdateTaskAsync(
        Guid actorMemberId,
        string actorMemberName,
        TodoItem incoming,
        DateTimeOffset? expectedUpdatedAt,
        DateTimeOffset serverNow,
        CancellationToken cancellationToken = default);

    Task<long> AdvanceSyncRevisionAsync(
        Guid? affectedAssigneeId = null,
        CancellationToken cancellationToken = default);

    Task<long> GetGlobalRevisionAsync(CancellationToken cancellationToken = default);

    Task<long> GetEffectiveMemberRevisionAsync(
        Guid memberId,
        CancellationToken cancellationToken = default);
}
