using TodoAgent.Domain.Models;

namespace TodoAgent.Domain.Abstractions;

/// <summary>
/// Compile-time read-only contract exposed to AI agent tools so write operations are structurally impossible.
/// </summary>
public interface ITodoReadRepository
{
    Task<TodoItem?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<TodoItem>> GetByIdsAsync(
        IEnumerable<Guid> ids,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<TodoItem>> QueryAsync(
        TodoQuery query,
        DateOnly today,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<TodoItem>> SearchAsync(
        string searchText,
        int limit = 50,
        bool includeArchived = false,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<TodoItem>> ListOverdueAsync(
        DateOnly today,
        int limit = 50,
        CancellationToken cancellationToken = default);

    Task<WorkloadSummary> GetWorkloadSummaryAsync(
        DateOnly today,
        CancellationToken cancellationToken = default);
}
