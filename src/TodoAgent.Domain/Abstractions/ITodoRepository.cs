using TodoAgent.Domain.Agent;
using TodoAgent.Domain.Models;
using TodoAgent.Domain.Team;
using TodoAgent.Domain.Undo;

namespace TodoAgent.Domain.Abstractions;

/// <summary>
/// Full read/write persistence contract owned by the desktop application, undo service, and LAN sync host.
/// </summary>
public interface ITodoRepository : ITodoReadRepository
{
    Task InitializeAsync(CancellationToken cancellationToken = default);

    Task AddAsync(TodoItem item, CancellationToken cancellationToken = default);

    Task UpdateAsync(TodoItem item, CancellationToken cancellationToken = default);

    Task UpsertSnapshotAsync(TodoItem item, CancellationToken cancellationToken = default);

    Task<TodoItem?> DeleteAsync(Guid id, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<TodoItem>> ListAllTasksAsync(CancellationToken cancellationToken = default);

    Task<ApplyPlanResult> ApplyPlanAsync(
        AgentActionPlan plan,
        IReadOnlySet<Guid>? selectedActionIds,
        DateTimeOffset now,
        CancellationToken cancellationToken = default);

    Task RestoreUndoBatchAsync(UndoBatch batch, CancellationToken cancellationToken = default);

    Task UpsertTeamMemberAsync(TeamMember member, CancellationToken cancellationToken = default);

    Task DeleteTeamMemberAsync(Guid id, CancellationToken cancellationToken = default);

    Task ApplySyncSnapshotAsync(
        IReadOnlyList<TeamMember> members,
        IReadOnlyList<TodoItem> tasksToUpsert,
        IReadOnlyList<Guid> taskIdsToDelete,
        CancellationToken cancellationToken = default);
}
