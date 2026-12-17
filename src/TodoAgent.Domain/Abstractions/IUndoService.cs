using TodoAgent.Domain.Undo;

namespace TodoAgent.Domain.Abstractions;

/// <summary>
/// Manages bounded atomic undo history for single task deletions and batched agent plan applications.
/// </summary>
public interface IUndoService
{
    bool CanUndo { get; }

    bool CanRedo { get; }

    int Count { get; }

    int RedoCount { get; }

    UndoBatch? PeekLatest { get; }

    event EventHandler? StateChanged;

    void Push(UndoBatch batch);

    Task<UndoBatch?> UndoLatestAsync(CancellationToken cancellationToken = default);

    Task<UndoBatch?> RedoLatestAsync(CancellationToken cancellationToken = default);

    Task LoadPersistedHistoryAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    void Clear();
}

/// <summary>
/// Optional persistence store allowing Undo/Redo stacks to survive desktop restarts.
/// </summary>
public interface IUndoHistoryStore
{
    Task<(IReadOnlyList<UndoBatch> UndoStack, IReadOnlyList<UndoBatch> RedoStack)> LoadUndoHistoryAsync(
        CancellationToken cancellationToken = default);

    Task SaveUndoHistoryAsync(
        IReadOnlyList<UndoBatch> undoStack,
        IReadOnlyList<UndoBatch> redoStack,
        CancellationToken cancellationToken = default);
}
