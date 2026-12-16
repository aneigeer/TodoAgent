using TodoAgent.Domain.Agent;
using TodoAgent.Domain.Models;
using TodoAgent.Domain.Undo;

namespace TodoAgent.Domain.Abstractions;

/// <summary>
/// Full read/write persistence contract owned by the desktop application and undo service.
/// </summary>
public interface ITodoRepository : ITodoReadRepository
{
    Task InitializeAsync(CancellationToken cancellationToken = default);

    Task AddAsync(TodoItem item, CancellationToken cancellationToken = default);

    Task UpdateAsync(TodoItem item, CancellationToken cancellationToken = default);

    Task<TodoItem?> DeleteAsync(Guid id, CancellationToken cancellationToken = default);

    Task<ApplyPlanResult> ApplyPlanAsync(
        AgentActionPlan plan,
        IReadOnlySet<Guid>? selectedActionIds,
        DateTimeOffset now,
        CancellationToken cancellationToken = default);

    Task RestoreUndoBatchAsync(UndoBatch batch, CancellationToken cancellationToken = default);
}
