using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TodoAgent.Domain.Models;
using TodoAgent.Domain.Team;
using TodoAgent.Domain.Validation;
using TodoAgent.Infrastructure.Sync;

namespace TodoAgent.Infrastructure.Persistence;

/// <summary>
/// Handles team member directory, team workload queries, and persistent LAN sync device/session bindings
/// using BEGIN IMMEDIATE write transactions to prevent TOCTOU races.
/// </summary>
internal sealed class SqliteTeamMemberStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly SqliteConnectionContext _context;

    public SqliteTeamMemberStore(SqliteConnectionContext context)
    {
        _context = context;
    }

    public async Task<IReadOnlyList<TeamMember>> ListTeamMembersAsync(
        bool activeOnly = true,
        CancellationToken cancellationToken = default)
    {
        return await _context.ExecuteAsync(async connection =>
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

            return (IReadOnlyList<TeamMember>)members;
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<TeamMember?> GetTeamMemberByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        if (id == Guid.Empty)
        {
            return null;
        }

        return await _context.ExecuteAsync(async connection =>
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT id, name, role, skills_json, is_active, created_at FROM team_members WHERE id = @id";
            cmd.Parameters.AddWithValue("@id", id.ToString("D"));
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
                ? ReadTeamMember(reader)
                : null;
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<TeamMemberWorkload>> GetTeamWorkloadAsync(
        DateOnly today,
        CancellationToken cancellationToken = default)
    {
        var todayIso = SqliteTodoTaskStore.FormatDateOnly(today);

        return await _context.ExecuteAsync(async connection =>
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                SELECT
                    m.id,
                    m.name,
                    m.role,
                    m.skills_json,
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
            cmd.Parameters.AddWithValue("@today", todayIso);

            var result = new List<TeamMemberWorkload>();
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var id = Guid.Parse(reader.GetString(0));
                var name = reader.GetString(1);
                var role = (TeamRole)reader.GetInt32(2);
                var skills = JsonSerializer.Deserialize<List<string>>(reader.GetString(3), JsonOptions) ?? [];
                var active = reader.IsDBNull(4) ? 0 : reader.GetInt32(4);
                var overdue = reader.IsDBNull(5) ? 0 : reader.GetInt32(5);
                var highUrgent = reader.IsDBNull(6) ? 0 : reader.GetInt32(6);
                var completed = reader.IsDBNull(7) ? 0 : reader.GetInt32(7);

                result.Add(new TeamMemberWorkload(id, name, role, skills, active, overdue, highUrgent, completed));
            }

            return (IReadOnlyList<TeamMemberWorkload>)result;
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task UpsertTeamMemberAsync(TeamMember member, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(member);

        await _context.ExecuteAsync(async connection =>
        {
            await using var transaction = SqliteConnectionContext.BeginImmediateTransaction(connection);
            try
            {
                await UpsertTeamMemberInternalAsync(connection, transaction, member, cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteTeamMemberAsync(Guid id, CancellationToken cancellationToken = default)
    {
        if (id == Guid.Empty)
        {
            return;
        }

        await _context.ExecuteAsync(async connection =>
        {
            await using var transaction = SqliteConnectionContext.BeginImmediateTransaction(connection);

            try
            {
                await using (var clearCmd = connection.CreateCommand())
                {
                    clearCmd.Transaction = transaction;
                    clearCmd.CommandText = "UPDATE todo_items SET assignee_id = NULL, assignee_name = NULL WHERE assignee_id = @id";
                    clearCmd.Parameters.AddWithValue("@id", id.ToString("D"));
                    await clearCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                await using (var delSessionCmd = connection.CreateCommand())
                {
                    delSessionCmd.Transaction = transaction;
                    delSessionCmd.CommandText = "DELETE FROM team_sync_sessions WHERE member_id = @id";
                    delSessionCmd.Parameters.AddWithValue("@id", id.ToString("D"));
                    await delSessionCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                await using (var delCmd = connection.CreateCommand())
                {
                    delCmd.Transaction = transaction;
                    delCmd.CommandText = "DELETE FROM team_members WHERE id = @id";
                    delCmd.Parameters.AddWithValue("@id", id.ToString("D"));
                    await delCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<TeamSyncSessionRecord?> GetSessionByMemberIdAsync(
        Guid memberId,
        CancellationToken cancellationToken = default)
    {
        if (memberId == Guid.Empty)
        {
            return null;
        }

        return await _context.ExecuteAsync(
            connection => GetSessionByMemberIdInternalAsync(connection, transaction: null, memberId, cancellationToken),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<TeamSyncSessionRecord?> GetSessionByTokenHashAsync(
        string sessionTokenHash,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sessionTokenHash))
        {
            return null;
        }

        return await _context.ExecuteAsync(async connection =>
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                SELECT member_id, device_credential_hash, session_token_hash, updated_at, expires_at
                FROM team_sync_sessions
                WHERE session_token_hash = @token_hash
                """;
            cmd.Parameters.AddWithValue("@token_hash", sessionTokenHash);

            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
                ? ReadSession(reader)
                : null;
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task UpsertSessionAsync(
        TeamSyncSessionRecord session,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);

        await _context.ExecuteAsync(async connection =>
        {
            await using var transaction = SqliteConnectionContext.BeginImmediateTransaction(connection);
            try
            {
                await UpsertSessionInternalAsync(connection, transaction, session, cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteSessionByMemberIdAsync(
        Guid memberId,
        CancellationToken cancellationToken = default)
    {
        if (memberId == Guid.Empty)
        {
            return;
        }

        await _context.ExecuteAsync(async connection =>
        {
            await using var transaction = SqliteConnectionContext.BeginImmediateTransaction(connection);
            try
            {
                await using var cmd = connection.CreateCommand();
                cmd.Transaction = transaction;
                cmd.CommandText = "DELETE FROM team_sync_sessions WHERE member_id = @member_id";
                cmd.Parameters.AddWithValue("@member_id", memberId.ToString("D"));
                await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<AtomicJoinResult> AtomicJoinSubordinateAsync(
        string requestedName,
        IReadOnlyList<string> skills,
        string deviceCredentialHash,
        string sessionTokenHash,
        DateTimeOffset now,
        DateTimeOffset expiresAt,
        CancellationToken cancellationToken = default)
    {
        var trimmedName = requestedName.Trim();

        return await _context.ExecuteAsync(async connection =>
        {
            await using var transaction = SqliteConnectionContext.BeginImmediateTransaction(connection);
            try
            {
                string leaderName = "领导";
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
                    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                    return new AtomicJoinResult(AtomicJoinOutcome.LeaderImpersonationBlocked, null, leaderName);
                }

                if (existing is not null)
                {
                    var existingBinding = await GetSessionByMemberIdInternalAsync(
                        connection, transaction, existing.Id, cancellationToken).ConfigureAwait(false);

                    if (existingBinding is not null && !FixedTimeEquals(existingBinding.DeviceCredentialHash, deviceCredentialHash))
                    {
                        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                        return new AtomicJoinResult(AtomicJoinOutcome.BoundToAnotherDevice, null, leaderName);
                    }
                }

                TeamMember member;
                if (existing is not null)
                {
                    var nextSkills = skills is { Count: > 0 } ? skills : existing.Skills;
                    existing.UpdateProfile(existing.Name, TeamRole.Member, nextSkills, isActive: true);
                    member = existing;
                }
                else
                {
                    member = TeamMember.Create(trimmedName, TeamRole.Member, now, skills);
                }

                await UpsertTeamMemberInternalAsync(connection, transaction, member, cancellationToken).ConfigureAwait(false);
                await UpsertSessionInternalAsync(
                    connection,
                    transaction,
                    new TeamSyncSessionRecord(member.Id, deviceCredentialHash, sessionTokenHash, now, expiresAt),
                    cancellationToken).ConfigureAwait(false);

                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return new AtomicJoinResult(AtomicJoinOutcome.Succeeded, member, leaderName);
            }
            catch
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }, cancellationToken).ConfigureAwait(false);
    }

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

    private static async Task<TeamSyncSessionRecord?> GetSessionByMemberIdInternalAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        Guid memberId,
        CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            SELECT member_id, device_credential_hash, session_token_hash, updated_at, expires_at
            FROM team_sync_sessions
            WHERE member_id = @member_id
            """;
        cmd.Parameters.AddWithValue("@member_id", memberId.ToString("D"));

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? ReadSession(reader)
            : null;
    }

    public async Task<AtomicTaskUpdateResult> AtomicUpdateTaskAsync(
        Guid actorMemberId,
        string actorMemberName,
        TodoItem incoming,
        DateTimeOffset? expectedUpdatedAt,
        DateTimeOffset serverNow,
        CancellationToken cancellationToken = default)
    {
        return await _context.ExecuteAsync(async connection =>
        {
            await using var transaction = SqliteConnectionContext.BeginImmediateTransaction(connection);
            try
            {
                var existing = await SqliteTodoTaskStore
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

                    if (!TodoItem.CanTransition(TodoStatus.Pending, incoming.Status))
                    {
                        throw new DomainException(
                            "INVALID_STATUS_TRANSITION",
                            $"Cannot create task directly in status {incoming.Status}.");
                    }

                    var personalTask = TodoItem.Rehydrate(
                        incoming.Id,
                        incoming.Title,
                        incoming.Notes,
                        incoming.Status,
                        incoming.Priority,
                        incoming.DueDate,
                        incoming.Tags,
                        incoming.SubTasks,
                        serverNow,
                        serverNow,
                        incoming.Status == TodoStatus.Completed ? serverNow : null,
                        actorMemberId,
                        actorMemberName,
                        assignedById: null,
                        assignedByName: null);

                    await SqliteTodoTaskStore
                        .UpsertItemInternalAsync(connection, transaction, personalTask, cancellationToken)
                        .ConfigureAwait(false);
                    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                    return new AtomicTaskUpdateResult(AtomicTaskUpdateOutcome.Succeeded, personalTask);
                }

                if (existing.AssigneeId != actorMemberId)
                {
                    await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                    return new AtomicTaskUpdateResult(
                        AtomicTaskUpdateOutcome.Forbidden,
                        null,
                        ErrorMessage: "只能更新指派给自己的任务。");
                }

                if (expectedUpdatedAt is { } exp && existing.UpdatedAt != exp.ToUniversalTime())
                {
                    await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                    return new AtomicTaskUpdateResult(
                        AtomicTaskUpdateOutcome.Conflict,
                        null,
                        ServerUpdatedAt: existing.UpdatedAt,
                        ErrorMessage: $"任务「{existing.Title}」已在服务端被更新，请先同步最新快照后再提交修改。");
                }

                if (!existing.CanTransitionTo(incoming.Status))
                {
                    throw new DomainException(
                        "INVALID_STATUS_TRANSITION",
                        $"Cannot transition task from {existing.Status} to {incoming.Status}.");
                }

                var effectiveUpdatedAt = serverNow > existing.UpdatedAt
                    ? serverNow
                    : existing.UpdatedAt.AddTicks(1);

                var completedAt = incoming.Status switch
                {
                    TodoStatus.Completed => existing.Status == TodoStatus.Completed
                        ? (existing.CompletedAt ?? serverNow)
                        : serverNow,
                    TodoStatus.Pending or TodoStatus.InProgress => null,
                    _ => existing.CompletedAt,
                };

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
                    effectiveUpdatedAt,
                    completedAt,
                    existing.AssigneeId,
                    existing.AssigneeName,
                    existing.AssignedById,
                    existing.AssignedByName);

                await SqliteTodoTaskStore
                    .UpsertItemInternalAsync(connection, transaction, sanitized, cancellationToken)
                    .ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return new AtomicTaskUpdateResult(AtomicTaskUpdateOutcome.Succeeded, sanitized);
            }
            catch
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<long> AdvanceSyncRevisionAsync(
        Guid? affectedAssigneeId = null,
        CancellationToken cancellationToken = default)
    {
        return await _context.ExecuteAsync(async connection =>
        {
            await using var transaction = SqliteConnectionContext.BeginImmediateTransaction(connection);
            try
            {
                long nextRev;
                await using (var selCmd = connection.CreateCommand())
                {
                    selCmd.Transaction = transaction;
                    selCmd.CommandText = "SELECT revision FROM sync_revisions WHERE scope_key = 'global'";
                    var val = await selCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                    var current = val is null || val == DBNull.Value ? 1L : Convert.ToInt64(val, CultureInfo.InvariantCulture);
                    nextRev = current + 1;
                }

                await UpsertRevisionAsync(connection, transaction, "global", nextRev, cancellationToken).ConfigureAwait(false);
                if (affectedAssigneeId is { } aid && aid != Guid.Empty)
                {
                    await UpsertRevisionAsync(connection, transaction, $"member:{aid:D}", nextRev, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await UpsertRevisionAsync(connection, transaction, "roster", nextRev, cancellationToken).ConfigureAwait(false);
                }

                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return nextRev;
            }
            catch
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    public Task<long> GetGlobalRevisionAsync(CancellationToken cancellationToken = default) =>
        _context.ExecuteAsync(async connection =>
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT COALESCE(MAX(revision), 1) FROM sync_revisions WHERE scope_key = 'global'";
            return (long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
        }, cancellationToken);

    public async Task<long> GetEffectiveMemberRevisionAsync(
        Guid memberId,
        CancellationToken cancellationToken = default)
    {
        return await _context.ExecuteAsync(async connection =>
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                SELECT COALESCE(MAX(revision), 1)
                FROM sync_revisions
                WHERE scope_key IN ('roster', @memberKey)
                """;
            cmd.Parameters.AddWithValue("@memberKey", $"member:{memberId:D}");
            var val = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            return val is null || val == DBNull.Value ? 1L : Convert.ToInt64(val, CultureInfo.InvariantCulture);
        }, cancellationToken).ConfigureAwait(false);
    }

    private static async Task UpsertRevisionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string scopeKey,
        long revision,
        CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            INSERT INTO sync_revisions (scope_key, revision)
            VALUES (@key, @rev)
            ON CONFLICT(scope_key) DO UPDATE SET revision = MAX(sync_revisions.revision, excluded.revision)
            """;
        cmd.Parameters.AddWithValue("@key", scopeKey);
        cmd.Parameters.AddWithValue("@rev", revision);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task UpsertSessionInternalAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        TeamSyncSessionRecord session,
        CancellationToken cancellationToken)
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
            session.ExpiresAt is { } exp
                ? exp.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)
                : DBNull.Value);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static bool FixedTimeEquals(string a, string b)
    {
        var aBytes = Encoding.UTF8.GetBytes(a);
        var bBytes = Encoding.UTF8.GetBytes(b);
        return aBytes.Length == bBytes.Length && CryptographicOperations.FixedTimeEquals(aBytes, bBytes);
    }

    private static TeamMember ReadTeamMember(SqliteDataReader reader)
    {
        var id = Guid.Parse(reader.GetString(0));
        var name = reader.GetString(1);
        var role = (TeamRole)reader.GetInt32(2);
        var skills = JsonSerializer.Deserialize<List<string>>(reader.GetString(3), JsonOptions) ?? [];
        var isActive = reader.GetInt32(4) != 0;
        var createdAt = DateTimeOffset.Parse(reader.GetString(5), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        return TeamMember.Rehydrate(id, name, role, skills, isActive, createdAt);
    }

    private static TeamSyncSessionRecord ReadSession(SqliteDataReader reader)
    {
        var memberId = Guid.Parse(reader.GetString(0));
        var deviceHash = reader.GetString(1);
        var tokenHash = reader.GetString(2);
        var updatedAt = DateTimeOffset.Parse(reader.GetString(3), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        DateTimeOffset? expiresAt = reader.IsDBNull(4)
            ? null
            : DateTimeOffset.Parse(reader.GetString(4), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        return new TeamSyncSessionRecord(memberId, deviceHash, tokenHash, updatedAt, expiresAt);
    }
}
