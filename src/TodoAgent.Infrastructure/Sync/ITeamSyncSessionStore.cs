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

/// <summary>
/// Persists device-credential bindings, TTL-bounded session tokens, and atomic join transactions
/// for LAN sync subordinates so identity binding and sessions survive Leader host restarts without TOCTOU races.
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
}
