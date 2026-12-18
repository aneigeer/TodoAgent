using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using TodoAgent.Domain.Abstractions;
using TodoAgent.Domain.Team;

namespace TodoAgent.Infrastructure.Sync;

internal sealed class LanTeamAccess(ITodoRepository repository, ITeamSyncSessionStore? sessionStore,
    TimeProvider timeProvider, int maxPairingFailures)
{
    private const int MaxTrackedIpEntries = 4096;
    private static readonly TimeSpan PairingFailureWindow = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan BasePairingLockout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaxPairingLockout = TimeSpan.FromMinutes(10);
    private string _pairingCode = string.Empty;
    private DateTimeOffset _lastIpEvictionUtc = DateTimeOffset.MinValue;
    private readonly ConcurrentDictionary<Guid, TeamSyncSessionRecord> _fallbackSessionsByMember = new();
    private readonly object _pairingLock = new();
    private readonly Dictionary<string, PairingAttemptState> _pairingAttemptsByIp = new(StringComparer.Ordinal);
    private readonly Queue<DateTimeOffset> _recentPairingFailures = new();

    public string PairingCode => _pairingCode;

    public void ResetPairingCode(string pairingCode)
    {
        lock (_pairingLock)
        {
            _pairingCode = pairingCode.Trim();
            _pairingAttemptsByIp.Clear();
            _recentPairingFailures.Clear();
            _lastIpEvictionUtc = DateTimeOffset.MinValue;
        }
    }

    public async Task RevokeMemberDeviceBindingAsync(Guid memberId, CancellationToken cancellationToken = default)
    {
        if (memberId == Guid.Empty)
        {
            return;
        }

        if (sessionStore is not null)
        {
            await sessionStore.DeleteSessionByMemberIdAsync(memberId, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            _fallbackSessionsByMember.TryRemove(memberId, out _);
        }
    }

    public async Task<AtomicJoinResult> AtomicJoinAsync(
        string requestedName,
        IReadOnlyList<string> skills,
        string deviceHash,
        string sessionTokenHash,
        DateTimeOffset now,
        DateTimeOffset expiresAt,
        CancellationToken cancellationToken)
    {
        if (sessionStore is not null)
        {
            return await sessionStore.AtomicJoinSubordinateAsync(
                requestedName,
                skills,
                deviceHash,
                sessionTokenHash,
                now,
                expiresAt,
                cancellationToken).ConfigureAwait(false);
        }

        var members = await repository.ListTeamMembersAsync(activeOnly: false, cancellationToken).ConfigureAwait(false);
        var leaderName = members.FirstOrDefault(m => m.IsLeader)?.Name ?? "领导";
        var existing = members.FirstOrDefault(m => string.Equals(m.Name, requestedName, StringComparison.OrdinalIgnoreCase));
        if (existing is { IsLeader: true })
        {
            return new AtomicJoinResult(AtomicJoinOutcome.LeaderImpersonationBlocked, null, leaderName);
        }

        if (existing is not null
            && _fallbackSessionsByMember.TryGetValue(existing.Id, out var binding)
            && !FixedTimeEqualsAscii(binding.DeviceCredentialHash, deviceHash))
        {
            return new AtomicJoinResult(AtomicJoinOutcome.BoundToAnotherDevice, null, leaderName);
        }

        TeamMember member;
        if (existing is not null)
        {
            existing.UpdateProfile(existing.Name, TeamRole.Member, skills.Count > 0 ? skills : existing.Skills, true);
            member = existing;
        }
        else
        {
            member = TeamMember.Create(requestedName, TeamRole.Member, now, skills);
        }

        await repository.UpsertTeamMemberAsync(member, cancellationToken).ConfigureAwait(false);
        _fallbackSessionsByMember[member.Id] = new TeamSyncSessionRecord(member.Id, deviceHash, sessionTokenHash, now, expiresAt);
        return new AtomicJoinResult(AtomicJoinOutcome.Succeeded, member, leaderName);
    }

    public async Task<TeamMember?> AuthenticateMemberTokenAsync(
        IHeaderDictionary headers,
        CancellationToken cancellationToken)
    {
        var token = headers[TeamSyncMapper.MemberTokenHeader].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        var tokenHash = TeamSyncMapper.ComputeCredentialHash(token);
        TeamSyncSessionRecord? session;
        if (sessionStore is not null)
        {
            session = await sessionStore.GetSessionByTokenHashAsync(tokenHash, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            session = _fallbackSessionsByMember.Values.FirstOrDefault(s => FixedTimeEqualsAscii(s.SessionTokenHash, tokenHash));
        }

        if (session is null)
        {
            return null;
        }

        // Enforce real session token TTL expiration.
        var now = timeProvider.GetUtcNow();
        if (session.ExpiresAt is { } expiresAt && now >= expiresAt)
        {
            return null;
        }

        var member = await repository.GetTeamMemberByIdAsync(session.MemberId, cancellationToken).ConfigureAwait(false);
        return member is { IsActive: true, IsLeader: false } ? member : null;
    }

    public PairingCheckResult CheckPairing(IHeaderDictionary headers, string remoteIp)
    {
        var now = timeProvider.GetUtcNow();
        lock (_pairingLock)
        {
            while (_recentPairingFailures.TryPeek(out var failure) && now - failure >= PairingFailureWindow)
            {
                _recentPairingFailures.Dequeue();
            }

            if (_recentPairingFailures.Count >= 100)
            {
                return PairingCheckResult.LockedOut;
            }

            EvictStaleIpEntriesIfNeeded(now);
            if (!_pairingAttemptsByIp.TryGetValue(remoteIp, out var state))
            {
                if (_pairingAttemptsByIp.Count >= MaxTrackedIpEntries)
                {
                    return PairingCheckResult.LockedOut;
                }

                state = new PairingAttemptState();
                _pairingAttemptsByIp.Add(remoteIp, state);
            }

            if (state.LockedUntilUtc > now)
            {
                return PairingCheckResult.LockedOut;
            }

            if (IsPairingCodeValid(headers))
            {
                _pairingAttemptsByIp.Remove(remoteIp);
                return PairingCheckResult.Valid;
            }

            _recentPairingFailures.Enqueue(now);
            if (now - state.LastFailureUtc > PairingFailureWindow)
            {
                state.FailureCount = 0;
            }

            state.FailureCount++;
            state.LastFailureUtc = now;
            if (state.FailureCount >= maxPairingFailures)
            {
                var exponent = Math.Min(state.FailureCount - maxPairingFailures, 5);
                var lockoutSeconds = Math.Min(BasePairingLockout.TotalSeconds * Math.Pow(2, exponent),
                    MaxPairingLockout.TotalSeconds);
                state.LockedUntilUtc = now.AddSeconds(lockoutSeconds);
            }

            return PairingCheckResult.Invalid;
        }
    }

    private void EvictStaleIpEntriesIfNeeded(DateTimeOffset now)
    {
        if (now - _lastIpEvictionUtc < PairingFailureWindow)
        {
            return;
        }

        _lastIpEvictionUtc = now;
        var staleThreshold = now - (PairingFailureWindow * 2);
        foreach (var (ip, entry) in _pairingAttemptsByIp)
        {
            if (entry.LockedUntilUtc <= now && entry.LastFailureUtc < staleThreshold)
            {
                _pairingAttemptsByIp.Remove(ip);
            }
        }
    }

    private bool IsPairingCodeValid(IHeaderDictionary headers)
    {
        var provided = headers[TeamSyncMapper.PairingCodeHeader].FirstOrDefault();
        if (string.IsNullOrEmpty(provided))
        {
            return false;
        }

        return FixedTimeEqualsAscii(_pairingCode, provided.Trim());
    }

    private static bool FixedTimeEqualsAscii(string expected, string actual)
    {
        var expectedBytes = Encoding.UTF8.GetBytes(expected);
        var actualBytes = Encoding.UTF8.GetBytes(actual);
        return expectedBytes.Length == actualBytes.Length
               && CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes);
    }

    public enum PairingCheckResult
    {
        Valid = 0,
        Invalid = 1,
        LockedOut = 2,
    }

    private sealed class PairingAttemptState
    {
        public int FailureCount { get; set; }

        public DateTimeOffset LastFailureUtc { get; set; } = DateTimeOffset.MinValue;

        public DateTimeOffset LockedUntilUtc { get; set; } = DateTimeOffset.MinValue;
    }
}
