namespace TodoAgent.Infrastructure.Sync;

public sealed record TeamSyncSessionRecord(
    Guid MemberId,
    string DeviceCredentialHash,
    string SessionTokenHash,
    DateTimeOffset UpdatedAt);

/// <summary>
/// Persists device-credential bindings and active session token hashes for LAN sync subordinates
/// so identity binding and sessions survive Leader host restarts.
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
}
