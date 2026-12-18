using TodoAgent.Domain.Abstractions;
using TodoAgent.Domain.Models;
using TodoAgent.Domain.Undo;
using TodoAgent.Infrastructure.Persistence;

namespace TodoAgent.Tests.Infrastructure;

public sealed class UndoPersistenceTests
{
    [Fact]
    public async Task UndoService_SurfacesPersistenceErrorsViaEvent()
    {
        using var db = new TestDatabase();
        using var repo = db.Open();
        await repo.InitializeAsync();

        var errorTcs = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var undo = new UndoService(
            repo,
            historyStore: new ThrowingUndoHistoryStore(),
            onPersistenceError: ex => errorTcs.TrySetResult(ex));

        var item = TodoItem.Create("t", DateTimeOffset.UtcNow);
        undo.Push(UndoBatch.ForDeletedTask(item, DateTimeOffset.UtcNow));

        var surfaced = await errorTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains("disk full", surfaced.Message, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class ThrowingUndoHistoryStore : IUndoHistoryStore
    {
        public Task<(IReadOnlyList<UndoBatch> UndoStack, IReadOnlyList<UndoBatch> RedoStack)> LoadUndoHistoryAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<(IReadOnlyList<UndoBatch>, IReadOnlyList<UndoBatch>)>(([], []));

        public Task SaveUndoHistoryAsync(IReadOnlyList<UndoBatch> undoStack, IReadOnlyList<UndoBatch> redoStack, CancellationToken cancellationToken = default) =>
            throw new IOException("Simulated disk full error");
    }
}
