using Microsoft.Data.Sqlite;
using Serilog;
using TodoAgent.Domain.Abstractions;
using TodoAgent.Domain.Agent;
using TodoAgent.Domain.Models;
using TodoAgent.Domain.Team;
using TodoAgent.Domain.Undo;
using TodoAgent.Infrastructure.Sync;

namespace TodoAgent.Infrastructure.Persistence;

/// <summary>
/// SQLite + FTS5 (trigram) facade implementing <see cref="ITodoRepository"/> and <see cref="ITeamSyncSessionStore"/>,
/// delegating to focused domain stores (<see cref="SqliteTodoTaskStore"/>, <see cref="SqliteTeamMemberStore"/>,
/// and <see cref="SqlitePlanTransactionStore"/>).
/// </summary>
public sealed class SqliteTodoRepository : ITodoRepository, ITeamSyncSessionStore, IUndoHistoryStore, IAgentRunStore, IDisposable
{
    private readonly SqliteConnectionContext _context;
    private readonly SqliteTodoTaskStore _tasks;
    private readonly SqliteTeamMemberStore _team;
    private readonly SqlitePlanTransactionStore _transactions;

    public SqliteTodoRepository(string connectionString, ILogger? logger = null)
    {
        _context = new SqliteConnectionContext(connectionString, logger);
        _tasks = new SqliteTodoTaskStore(_context, logger);
        _team = new SqliteTeamMemberStore(_context);
        _transactions = new SqlitePlanTransactionStore(_context, logger);
    }

    public static SqliteTodoRepository FromDatabasePath(string databasePath, ILogger? logger = null)
    {
        if (string.IsNullOrWhiteSpace(databasePath))
        {
            throw new ArgumentException("Database path cannot be empty.", nameof(databasePath));
        }

        var directory = Path.GetDirectoryName(databasePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Default,
        };

        return new SqliteTodoRepository(builder.ToString(), logger);
    }

    public Task InitializeAsync(CancellationToken cancellationToken = default) =>
        _context.InitializeSchemaAsync(cancellationToken);

    public Task<TodoItem?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        _tasks.GetByIdAsync(id, cancellationToken);

    public Task<IReadOnlyList<TodoItem>> GetByIdsAsync(
        IEnumerable<Guid> ids,
        CancellationToken cancellationToken = default) =>
        _tasks.GetByIdsAsync(ids, cancellationToken);

    public Task<IReadOnlyList<TodoItem>> ListAllTasksAsync(CancellationToken cancellationToken = default) =>
        _tasks.ListAllTasksAsync(cancellationToken);

    public Task<IReadOnlyList<TodoItem>> QueryAsync(
        TodoQuery query,
        DateOnly today,
        CancellationToken cancellationToken = default) =>
        _tasks.QueryAsync(query, today, cancellationToken);

    public Task<bool> HasActiveTitleAsync(string title, CancellationToken cancellationToken = default) =>
        _tasks.HasActiveTitleAsync(title, cancellationToken);

    public Task<IReadOnlyList<TodoItem>> SearchAsync(
        string searchText,
        int limit = 50,
        bool includeArchived = false,
        CancellationToken cancellationToken = default) =>
        _tasks.SearchAsync(searchText, limit, includeArchived, cancellationToken);

    public Task<IReadOnlyList<TodoItem>> ListOverdueAsync(
        DateOnly today,
        int limit = 50,
        CancellationToken cancellationToken = default) =>
        _tasks.ListOverdueAsync(today, limit, cancellationToken);

    public Task<IReadOnlyList<TodoItem>> ListTasksByAssigneeAsync(
        Guid assigneeId,
        CancellationToken cancellationToken = default) =>
        _tasks.ListTasksByAssigneeAsync(assigneeId, cancellationToken);

    internal Task<SqliteTodoTaskStore.TaskSearchIndexDelta> ReadSearchIndexDeltaAsync(
        long? previousRevision, CancellationToken cancellationToken) =>
        _tasks.ReadSearchIndexDeltaAsync(previousRevision, cancellationToken);

    internal Task<IReadOnlyList<TodoItem>> ListSearchCandidatesAsync(
        bool includeArchived,
        int maxCount = 500,
        CancellationToken cancellationToken = default) =>
        _tasks.ListSearchCandidatesAsync(includeArchived, maxCount, cancellationToken);

    public Task<WorkloadSummary> GetWorkloadSummaryAsync(
        DateOnly today,
        Guid? assigneeId = null,
        CancellationToken cancellationToken = default,
        bool includeUnassigned = false) =>
        _tasks.GetWorkloadSummaryAsync(today, assigneeId, cancellationToken, includeUnassigned);

    public Task<IReadOnlyList<TeamMember>> ListTeamMembersAsync(
        bool activeOnly = true,
        CancellationToken cancellationToken = default) =>
        _team.ListTeamMembersAsync(activeOnly, cancellationToken);

    public Task<TeamMember?> GetTeamMemberByIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        _team.GetTeamMemberByIdAsync(id, cancellationToken);

    public Task<IReadOnlyList<TeamMemberWorkload>> GetTeamWorkloadAsync(
        DateOnly today,
        CancellationToken cancellationToken = default) =>
        _team.GetTeamWorkloadAsync(today, cancellationToken);

    public Task UpsertTeamMemberAsync(TeamMember member, CancellationToken cancellationToken = default) =>
        _team.UpsertTeamMemberAsync(member, cancellationToken);

    public Task DeleteTeamMemberAsync(Guid id, CancellationToken cancellationToken = default) =>
        _team.DeleteTeamMemberAsync(id, cancellationToken);

    public Task AddAsync(TodoItem item, CancellationToken cancellationToken = default) =>
        _tasks.AddAsync(item, cancellationToken);

    public Task UpdateAsync(TodoItem item, CancellationToken cancellationToken = default) =>
        _tasks.UpdateAsync(item, cancellationToken);

    public Task UpsertSnapshotAsync(TodoItem item, CancellationToken cancellationToken = default) =>
        _tasks.UpsertSnapshotAsync(item, cancellationToken);

    public Task<TodoItem?> DeleteAsync(Guid id, CancellationToken cancellationToken = default) =>
        _tasks.DeleteAsync(id, cancellationToken);

    public Task<ApplyPlanResult> ApplyPlanAsync(
        AgentActionPlan plan,
        IReadOnlySet<Guid>? selectedActionIds,
        DateTimeOffset now,
        CancellationToken cancellationToken = default) =>
        _transactions.ApplyPlanAsync(plan, selectedActionIds, now, cancellationToken);

    public Task RestoreUndoBatchAsync(UndoBatch batch, CancellationToken cancellationToken = default) =>
        _transactions.RestoreUndoBatchAsync(batch, cancellationToken);

    public Task ApplySyncSnapshotAsync(
        IReadOnlyList<TeamMember> members,
        IReadOnlyList<TodoItem> tasksToUpsert,
        IReadOnlyList<Guid> taskIdsToDelete,
        CancellationToken cancellationToken = default) =>
        _transactions.ApplySyncSnapshotAsync(members, tasksToUpsert, taskIdsToDelete, cancellationToken);

    public Task<TeamSyncSessionRecord?> GetSessionByMemberIdAsync(
        Guid memberId,
        CancellationToken cancellationToken = default) =>
        _team.GetSessionByMemberIdAsync(memberId, cancellationToken);

    public Task<TeamSyncSessionRecord?> GetSessionByTokenHashAsync(
        string sessionTokenHash,
        CancellationToken cancellationToken = default) =>
        _team.GetSessionByTokenHashAsync(sessionTokenHash, cancellationToken);

    public Task UpsertSessionAsync(
        TeamSyncSessionRecord session,
        CancellationToken cancellationToken = default) =>
        _team.UpsertSessionAsync(session, cancellationToken);

    public Task DeleteSessionByMemberIdAsync(
        Guid memberId,
        CancellationToken cancellationToken = default) =>
        _team.DeleteSessionByMemberIdAsync(memberId, cancellationToken);

    public Task<AtomicJoinResult> AtomicJoinSubordinateAsync(
        string requestedName,
        IReadOnlyList<string> skills,
        string deviceCredentialHash,
        string sessionTokenHash,
        DateTimeOffset now,
        DateTimeOffset expiresAt,
        CancellationToken cancellationToken = default) =>
        _team.AtomicJoinSubordinateAsync(requestedName, skills, deviceCredentialHash, sessionTokenHash, now, expiresAt, cancellationToken);

    public Task<AtomicTaskUpdateResult> AtomicUpdateTaskAsync(
        Guid actorMemberId,
        string actorMemberName,
        TodoItem incoming,
        DateTimeOffset? expectedUpdatedAt,
        DateTimeOffset serverNow,
        CancellationToken cancellationToken = default) =>
        _team.AtomicUpdateTaskAsync(actorMemberId, actorMemberName, incoming, expectedUpdatedAt, serverNow, cancellationToken);

    public Task<long> AdvanceSyncRevisionAsync(
        Guid? affectedAssigneeId = null,
        CancellationToken cancellationToken = default) =>
        _team.AdvanceSyncRevisionAsync(affectedAssigneeId, cancellationToken);

    public Task<long> GetGlobalRevisionAsync(CancellationToken cancellationToken = default) =>
        _team.GetGlobalRevisionAsync(cancellationToken);

    public Task<long> GetEffectiveMemberRevisionAsync(
        Guid memberId,
        CancellationToken cancellationToken = default) =>
        _team.GetEffectiveMemberRevisionAsync(memberId, cancellationToken);

    public Task<(IReadOnlyList<UndoBatch> UndoStack, IReadOnlyList<UndoBatch> RedoStack)> LoadUndoHistoryAsync(
        CancellationToken cancellationToken = default) =>
        _transactions.LoadUndoHistoryAsync(cancellationToken);

    public Task SaveUndoHistoryAsync(
        IReadOnlyList<UndoBatch> undoStack,
        IReadOnlyList<UndoBatch> redoStack,
        CancellationToken cancellationToken = default) =>
        _transactions.SaveUndoHistoryAsync(undoStack, redoStack, cancellationToken);

    internal Task<Dictionary<Guid, (string ContentHash, float[] Vector)>> LoadTaskEmbeddingsAsync(
        string modelName,
        CancellationToken cancellationToken = default) =>
        _tasks.LoadTaskEmbeddingsAsync(modelName, cancellationToken);

    internal Task UpsertTaskEmbeddingsAsync(
        string modelName,
        IReadOnlyList<(Guid TaskId, string ContentHash, float[] Vector)> entries,
        DateTimeOffset now,
        CancellationToken cancellationToken = default) =>
        _tasks.UpsertTaskEmbeddingsAsync(modelName, entries, now, cancellationToken);

    public Task SavePendingAgentRunAsync(
        Guid runId,
        string planJson,
        string traceJson,
        DateTimeOffset now,
        CancellationToken cancellationToken = default) =>
        _transactions.SavePendingAgentRunAsync(runId, planJson, traceJson, now, cancellationToken);

    public Task<(Guid RunId, string PlanJson, string TraceJson)?> LoadLatestPendingAgentRunAsync(
        CancellationToken cancellationToken = default) =>
        _transactions.LoadLatestPendingAgentRunAsync(cancellationToken);

    public Task ClearPendingAgentRunsAsync(CancellationToken cancellationToken = default) =>
        _transactions.ClearPendingAgentRunsAsync(cancellationToken);

    public Task MarkPendingAgentRunsAsync(
        string finalStatus,
        DateTimeOffset now,
        CancellationToken cancellationToken = default) =>
        _transactions.MarkPendingAgentRunsAsync(finalStatus, now, cancellationToken);

    public Task<IReadOnlyList<PersistedAgentRun>> ListRecentRunsAsync(
        int limit = 20,
        CancellationToken cancellationToken = default) =>
        _transactions.ListRecentRunsAsync(limit, cancellationToken);

    public void Dispose() => _context.Dispose();
}
