using TodoAgent.Domain.Abstractions;
using TodoAgent.Domain.Agent;
using TodoAgent.Domain.Models;
using TodoAgent.Domain.Team;
using TodoAgent.Domain.Undo;

namespace TodoAgent.Tests.Domain;

public sealed class UndoServiceTests
{
    private static readonly DateTimeOffset BaseUtc = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task UndoService_ShouldRestoreLifoEnforceCapacityAndPreserveBatchOnFailure()
    {
        var repository = new FakeTodoRepository();
        using var undoService = new UndoService(repository, maxCapacity: 2);
        var stateChanges = 0;
        undoService.StateChanged += (_, _) => stateChanges++;

        // Empty batch must be ignored.
        undoService.Push(UndoBatch.Create("No-op", BaseUtc));
        Assert.False(undoService.CanUndo);
        Assert.Equal(0, stateChanges);

        var item1 = TodoItem.Create("Task 1", BaseUtc);
        var item2 = TodoItem.Create("Task 2", BaseUtc);
        var item3 = TodoItem.Create("Task 3", BaseUtc);

        undoService.Push(UndoBatch.ForDeletedTask(item1, BaseUtc));
        undoService.Push(UndoBatch.ForDeletedTask(item2, BaseUtc.AddSeconds(1)));
        undoService.Push(UndoBatch.ForDeletedTask(item3, BaseUtc.AddSeconds(2)));

        // Capacity is 2, so item1 was evicted.
        Assert.Equal(2, undoService.Count);
        Assert.Equal("Deleted \"Task 3\"", undoService.PeekLatest?.Description);

        // Failure during restore must keep the batch intact.
        repository.ThrowOnRestore = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => undoService.UndoLatestAsync());
        Assert.Equal(2, undoService.Count);

        repository.ThrowOnRestore = false;
        var undoneFirst = await undoService.UndoLatestAsync();
        Assert.NotNull(undoneFirst);
        Assert.Equal(item3.Id, undoneFirst.PreviousStates[0].Id);
        Assert.Equal(1, undoService.Count);

        var undoneSecond = await undoService.UndoLatestAsync();
        Assert.NotNull(undoneSecond);
        Assert.Equal(item2.Id, undoneSecond.PreviousStates[0].Id);
        Assert.False(undoService.CanUndo);

        Assert.Null(await undoService.UndoLatestAsync());
        Assert.Equal(2, repository.RestoredBatches.Count);
        Assert.True(stateChanges >= 5);
    }

    private sealed class FakeTodoRepository : ITodoRepository
    {
        public bool ThrowOnRestore { get; set; }

        public List<UndoBatch> RestoredBatches { get; } = [];

        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<TodoItem?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult<TodoItem?>(null);

        public Task<IReadOnlyList<TodoItem>> GetByIdsAsync(IEnumerable<Guid> ids, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<TodoItem>>([]);

        public Task<IReadOnlyList<TodoItem>> QueryAsync(TodoQuery query, DateOnly today, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<TodoItem>>([]);

        public Task<bool> HasActiveTitleAsync(string title, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);

        public Task<IReadOnlyList<TodoItem>> SearchAsync(
            string searchText,
            int limit = 50,
            bool includeArchived = false,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<TodoItem>>([]);

        public Task<IReadOnlyList<TodoItem>> ListOverdueAsync(DateOnly today, int limit = 50, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<TodoItem>>([]);

        public Task<IReadOnlyList<TodoItem>> ListTasksByAssigneeAsync(Guid assigneeId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<TodoItem>>([]);

        public Task<WorkloadSummary> GetWorkloadSummaryAsync(DateOnly today, Guid? assigneeId = null, CancellationToken cancellationToken = default, bool includeUnassigned = false) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<TeamMember>> ListTeamMembersAsync(bool activeOnly = true, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<TeamMember>>([]);

        public Task<TeamMember?> GetTeamMemberByIdAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult<TeamMember?>(null);

        public Task<IReadOnlyList<TeamMemberWorkload>> GetTeamWorkloadAsync(DateOnly today, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<TeamMemberWorkload>>([]);

        public Task AddAsync(TodoItem item, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task UpdateAsync(TodoItem item, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task UpsertSnapshotAsync(TodoItem item, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<TodoItem?> DeleteAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult<TodoItem?>(null);

        public Task<IReadOnlyList<TodoItem>> ListAllTasksAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<TodoItem>>([]);

        public Task UpsertTeamMemberAsync(TeamMember member, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task DeleteTeamMemberAsync(Guid id, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task ApplySyncSnapshotAsync(
            IReadOnlyList<TeamMember> members,
            IReadOnlyList<TodoItem> tasksToUpsert,
            IReadOnlyList<Guid> taskIdsToDelete,
            CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<ApplyPlanResult> ApplyPlanAsync(
            AgentActionPlan plan,
            IReadOnlySet<Guid>? selectedActionIds,
            DateTimeOffset now,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task RestoreUndoBatchAsync(UndoBatch batch, CancellationToken cancellationToken = default)
        {
            if (ThrowOnRestore)
            {
                throw new InvalidOperationException("Simulated storage error");
            }

            RestoredBatches.Add(batch);
            return Task.CompletedTask;
        }
    }
}
