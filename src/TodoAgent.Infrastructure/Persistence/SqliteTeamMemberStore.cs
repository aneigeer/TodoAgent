using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TodoAgent.Domain.Models;
using TodoAgent.Domain.Team;
using TodoAgent.Infrastructure.Sync;

namespace TodoAgent.Infrastructure.Persistence;

/// <summary>
/// Handles team member directory, team workload queries, sync revisions, and LAN sync session bindings.
/// </summary>
internal sealed class SqliteTeamMemberStore(SqliteConnectionContext context)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public Task<IReadOnlyList<TeamMember>> ListTeamMembersAsync(
        bool activeOnly = true,
        CancellationToken cancellationToken = default) =>
        context.ExecuteAsync<IReadOnlyList<TeamMember>>(async connection =>
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = activeOnly
                ? "SELECT id, name, role, skills_json, is_active, created_at FROM team_members WHERE is_active = 1 ORDER BY role ASC, name ASC"
                : "SELECT id, name, role, skills_json, is_active, created_at FROM team_members ORDER BY role ASC, name ASC";

            var members = new List<TeamMember>();
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                members.Add(ReadTeamMember(reader));
            }

            return members;
        }, cancellationToken);

    public Task<TeamMember?> GetTeamMemberByIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        id == Guid.Empty
            ? Task.FromResult<TeamMember?>(null)
            : context.ExecuteAsync(async connection =>
            {
                await using var cmd = connection.CreateCommand();
                cmd.CommandText = "SELECT id, name, role, skills_json, is_active, created_at FROM team_members WHERE id = @id";
                cmd.Parameters.AddWithValue("@id", id.ToString("D"));
                await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadTeamMember(reader) : null;
            }, cancellationToken);

    public Task<IReadOnlyList<TeamMemberWorkload>> GetTeamWorkloadAsync(
        DateOnly today,
        CancellationToken cancellationToken = default) =>
        context.ExecuteAsync<IReadOnlyList<TeamMemberWorkload>>(async connection =>
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                SELECT
                    m.id, m.name, m.role, m.skills_json,
                    SUM(CASE WHEN t.status IN (0, 1) THEN 1 ELSE 0 END) AS active_count,
                    SUM(CASE WHEN t.status IN (0, 1) AND t.due_date IS NOT NULL AND t.due_date < @today THEN 1 ELSE 0 END) AS overdue_count,
                    SUM(CASE WHEN t.status IN (0, 1) AND t.priority IN (2, 3) THEN 1 ELSE 0 END) AS high_urgent_count,
                    SUM(CASE WHEN t.status = 2 THEN 1 ELSE 0 END) AS completed_count
                FROM team_members m
                LEFT JOIN todo_items t ON t.assignee_id = m.id
                WHERE m.is_active = 1
                GROUP BY m.id, m.name, m.role, m.skills_json
                ORDER BY m.role ASC, active_count ASC, m.name ASC
                """;
            cmd.Parameters.AddWithValue("@today", SqliteTaskRows.FormatDateOnly(today));

            var result = new List<TeamMemberWorkload>();
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                result.Add(new TeamMemberWorkload(
                    Guid.Parse(reader.GetString(0)),
                    reader.GetString(1),
                    (TeamRole)reader.GetInt32(2),
                    JsonSerializer.Deserialize<List<string>>(reader.GetString(3), JsonOptions) ?? [],
                    reader.IsDBNull(4) ? 0 : reader.GetInt32(4),
                    reader.IsDBNull(5) ? 0 : reader.GetInt32(5),
                    reader.IsDBNull(6) ? 0 : reader.GetInt32(6),
                    reader.IsDBNull(7) ? 0 : reader.GetInt32(7)));
            }

            return result;
        }, cancellationToken);

    public Task UpsertTeamMemberAsync(TeamMember member, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(member);
        return context.WriteAsync(
            (connection, transaction) => UpsertTeamMemberInternalAsync(connection, transaction, member, cancellationToken),
            cancellationToken);
    }

    public Task DeleteTeamMemberAsync(Guid id, CancellationToken cancellationToken = default) =>
        id == Guid.Empty
            ? Task.CompletedTask
            : context.WriteAsync(async (connection, transaction) =>
            {
                await using var cmd = connection.CreateCommand();
                cmd.Transaction = transaction;
                cmd.CommandText = """
                    UPDATE todo_items SET assignee_id = NULL, assignee_name = NULL WHERE assignee_id = @id;
                    DELETE FROM team_sync_sessions WHERE member_id = @id;
                    DELETE FROM team_members WHERE id = @id;
                    """;
                cmd.Parameters.AddWithValue("@id", id.ToString("D"));
                await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }, cancellationToken);

    public Task<TeamSyncSessionRecord?> GetSessionByMemberIdAsync(Guid memberId, CancellationToken cancellationToken = default) =>
        memberId == Guid.Empty
            ? Task.FromResult<TeamSyncSessionRecord?>(null)
            : context.ExecuteAsync(
                connection => ReadSessionByColumnAsync(connection, null, "member_id", memberId.ToString("D"), cancellationToken),
                cancellationToken);

    public Task<TeamSyncSessionRecord?> GetSessionByTokenHashAsync(string sessionTokenHash, CancellationToken cancellationToken = default) =>
        string.IsNullOrWhiteSpace(sessionTokenHash)
            ? Task.FromResult<TeamSyncSessionRecord?>(null)
            : context.ExecuteAsync(
                connection => ReadSessionByColumnAsync(connection, null, "session_token_hash", sessionTokenHash, cancellationToken),
                cancellationToken);

    public Task UpsertSessionAsync(TeamSyncSessionRecord session, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        return context.WriteAsync(
            (connection, transaction) => UpsertSessionInternalAsync(connection, transaction, session, cancellationToken),
            cancellationToken);
    }

    public Task DeleteSessionByMemberIdAsync(Guid memberId, CancellationToken cancellationToken = default) =>
        memberId == Guid.Empty
            ? Task.CompletedTask
            : context.WriteAsync(async (connection, transaction) =>
            {
                await using var cmd = connection.CreateCommand();
                cmd.Transaction = transaction;
                cmd.CommandText = "DELETE FROM team_sync_sessions WHERE member_id = @member_id";
                cmd.Parameters.AddWithValue("@member_id", memberId.ToString("D"));
                await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }, cancellationToken);

    public Task<AtomicJoinResult> AtomicJoinSubordinateAsync(
        string requestedName,
        IReadOnlyList<string> skills,
        string deviceCredentialHash,
        string sessionTokenHash,
        DateTimeOffset now,
        DateTimeOffset expiresAt,
        CancellationToken cancellationToken = default)
    {
        var trimmedName = requestedName.Trim();
        return context.WriteAsync(async (connection, transaction) =>
        {
            var leaderName = "领导";
            TeamMember? existing = null;

            await using (var listCmd = connection.CreateCommand())
            {
                listCmd.Transaction = transaction;
                listCmd.CommandText = """
                    SELECT id, name, role, skills_json, is_active, created_at
                    FROM team_members
                    WHERE role = 0 OR name = @name COLLATE NOCASE
                    """;
                listCmd.Parameters.AddWithValue("@name", trimmedName);

                await using var reader = await listCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    var candidate = ReadTeamMember(reader);
                    if (candidate.IsLeader)
                    {
                        leaderName = candidate.Name;
                    }

                    if (string.Equals(candidate.Name, trimmedName, StringComparison.OrdinalIgnoreCase))
                    {
                        existing = candidate;
                    }
                }
            }

            if (existing is { IsLeader: true })
            {
                return new AtomicJoinResult(AtomicJoinOutcome.LeaderImpersonationBlocked, null, leaderName);
            }

            if (existing is not null)
            {
                var existingBinding = await ReadSessionByColumnAsync(
                    connection, transaction, "member_id", existing.Id.ToString("D"), cancellationToken).ConfigureAwait(false);
                if (existingBinding is not null && !FixedTimeEquals(existingBinding.DeviceCredentialHash, deviceCredentialHash))
                {
                    return new AtomicJoinResult(AtomicJoinOutcome.BoundToAnotherDevice, null, leaderName);
                }

                existing.UpdateProfile(existing.Name, TeamRole.Member, skills is { Count: > 0 } ? skills : existing.Skills, isActive: true);
            }

            var member = existing ?? TeamMember.Create(trimmedName, TeamRole.Member, now, skills);
            await UpsertTeamMemberInternalAsync(connection, transaction, member, cancellationToken).ConfigureAwait(false);
            await UpsertSessionInternalAsync(
                connection, transaction,
                new TeamSyncSessionRecord(member.Id, deviceCredentialHash, sessionTokenHash, now, expiresAt),
                cancellationToken).ConfigureAwait(false);

            return new AtomicJoinResult(AtomicJoinOutcome.Succeeded, member, leaderName);
        }, cancellationToken);
    }

    public Task<AtomicTaskUpdateResult> AtomicUpdateTaskAsync(
        Guid actorMemberId,
        string actorMemberName,
        TodoItem incoming,
        DateTimeOffset? expectedUpdatedAt,
        DateTimeOffset serverNow,
        CancellationToken cancellationToken = default) =>
        context.WriteAsync(async (connection, transaction) =>
        {
            var existing = await SqliteTaskRows
                .GetByIdInternalAsync(connection, transaction, incoming.Id, cancellationToken)
                .ConfigureAwait(false);

            if (existing is null)
            {
                await using var quotaCommand = connection.CreateCommand();
                quotaCommand.Transaction = transaction;
                quotaCommand.CommandText = """
                    SELECT COUNT(*) FROM (SELECT id FROM todo_items
                    WHERE assignee_id = @member AND assigned_by_id IS NULL LIMIT @quota)
                    """;
                quotaCommand.Parameters.AddWithValue("@member", actorMemberId.ToString("D"));
                quotaCommand.Parameters.AddWithValue("@quota", TeamSyncLimits.MaxMemberCreatedTasks);
                if ((long)(await quotaCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))! >= TeamSyncLimits.MaxMemberCreatedTasks)
                {
                    return new AtomicTaskUpdateResult(AtomicTaskUpdateOutcome.QuotaExceeded, null);
                }
            }

            var result = MemberTaskUpdate.Resolve(existing, incoming, actorMemberId, actorMemberName, expectedUpdatedAt, serverNow);
            if (result.Task is not null)
            {
                await SqliteTodoTaskStore.SaveAsync(connection, transaction, result.Task,
                    SqliteTodoTaskStore.WriteMode.Upsert, cancellationToken).ConfigureAwait(false);
            }

            return result;
        }, cancellationToken);

    public Task<long> AdvanceSyncRevisionAsync(Guid? affectedAssigneeId = null, CancellationToken cancellationToken = default) =>
        context.WriteAsync(async (connection, transaction) =>
        {
            await using var selCmd = connection.CreateCommand();
            selCmd.Transaction = transaction;
            selCmd.CommandText = "SELECT COALESCE(MAX(revision), 1) FROM sync_revisions WHERE scope_key = 'global'";
            var nextRev = Convert.ToInt64(await selCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture) + 1;

            await UpsertRevisionAsync(connection, transaction, "global", nextRev, cancellationToken).ConfigureAwait(false);
            var scope = affectedAssigneeId is { } aid && aid != Guid.Empty ? $"member:{aid:D}" : "roster";
            await UpsertRevisionAsync(connection, transaction, scope, nextRev, cancellationToken).ConfigureAwait(false);
            return nextRev;
        }, cancellationToken);

    public Task<long> GetGlobalRevisionAsync(CancellationToken cancellationToken = default) =>
        context.ExecuteAsync(async connection =>
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT COALESCE(MAX(revision), 1) FROM sync_revisions WHERE scope_key = 'global'";
            return Convert.ToInt64(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
        }, cancellationToken);

    public Task<long> GetEffectiveMemberRevisionAsync(Guid memberId, CancellationToken cancellationToken = default) =>
        context.ExecuteAsync(async connection =>
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT COALESCE(MAX(revision), 1) FROM sync_revisions WHERE scope_key IN ('roster', @memberKey)";
            cmd.Parameters.AddWithValue("@memberKey", $"member:{memberId:D}");
            return Convert.ToInt64(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
        }, cancellationToken);

    internal static async Task UpsertTeamMemberInternalAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        TeamMember member,
        CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            INSERT INTO team_members (id, name, role, skills_json, is_active, created_at)
            VALUES (@id, @name, @role, @skills_json, @is_active, @created_at)
            ON CONFLICT(id) DO UPDATE SET
                name = excluded.name,
                role = excluded.role,
                skills_json = excluded.skills_json,
                is_active = excluded.is_active
            """;
        cmd.Parameters.AddWithValue("@id", member.Id.ToString("D"));
        cmd.Parameters.AddWithValue("@name", member.Name);
        cmd.Parameters.AddWithValue("@role", (int)member.Role);
        cmd.Parameters.AddWithValue("@skills_json", JsonSerializer.Serialize(member.Skills, JsonOptions));
        cmd.Parameters.AddWithValue("@is_active", member.IsActive ? 1 : 0);
        cmd.Parameters.AddWithValue("@created_at", member.CreatedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<TeamSyncSessionRecord?> ReadSessionByColumnAsync(
        SqliteConnection connection, SqliteTransaction? transaction, string column, string value, CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = $"""
            SELECT member_id, device_credential_hash, session_token_hash, updated_at, expires_at
            FROM team_sync_sessions
            WHERE {column} = @val
            """;
        cmd.Parameters.AddWithValue("@val", value);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadSession(reader) : null;
    }

    private static async Task UpsertRevisionAsync(
        SqliteConnection connection, SqliteTransaction transaction, string scopeKey, long revision, CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            INSERT INTO sync_revisions (scope_key, revision) VALUES (@key, @rev)
            ON CONFLICT(scope_key) DO UPDATE SET revision = MAX(sync_revisions.revision, excluded.revision)
            """;
        cmd.Parameters.AddWithValue("@key", scopeKey);
        cmd.Parameters.AddWithValue("@rev", revision);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task UpsertSessionInternalAsync(
        SqliteConnection connection, SqliteTransaction transaction, TeamSyncSessionRecord session, CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            INSERT INTO team_sync_sessions (member_id, device_credential_hash, session_token_hash, updated_at, expires_at)
            VALUES (@member_id, @device_hash, @token_hash, @updated_at, @expires_at)
            ON CONFLICT(member_id) DO UPDATE SET
                device_credential_hash = excluded.device_credential_hash,
                session_token_hash = excluded.session_token_hash,
                updated_at = excluded.updated_at,
                expires_at = excluded.expires_at
            """;
        cmd.Parameters.AddWithValue("@member_id", session.MemberId.ToString("D"));
        cmd.Parameters.AddWithValue("@device_hash", session.DeviceCredentialHash);
        cmd.Parameters.AddWithValue("@token_hash", session.SessionTokenHash);
        cmd.Parameters.AddWithValue("@updated_at", session.UpdatedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue(
            "@expires_at",
            session.ExpiresAt is { } exp ? exp.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) : DBNull.Value);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static bool FixedTimeEquals(string a, string b)
    {
        var aBytes = Encoding.UTF8.GetBytes(a);
        var bBytes = Encoding.UTF8.GetBytes(b);
        return aBytes.Length == bBytes.Length && CryptographicOperations.FixedTimeEquals(aBytes, bBytes);
    }

    private static TeamMember ReadTeamMember(SqliteDataReader reader) => TeamMember.Rehydrate(
        Guid.Parse(reader.GetString(0)),
        reader.GetString(1),
        (TeamRole)reader.GetInt32(2),
        JsonSerializer.Deserialize<List<string>>(reader.GetString(3), JsonOptions) ?? [],
        reader.GetInt32(4) != 0,
        DateTimeOffset.Parse(reader.GetString(5), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));

    private static TeamSyncSessionRecord ReadSession(SqliteDataReader reader) => new(
        Guid.Parse(reader.GetString(0)),
        reader.GetString(1),
        reader.GetString(2),
        DateTimeOffset.Parse(reader.GetString(3), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
        reader.IsDBNull(4) ? null : DateTimeOffset.Parse(reader.GetString(4), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));
}
