using TodoAgent.Domain.Undo;

namespace TodoAgent.Domain.Abstractions;

/// <summary>
/// Manages bounded atomic undo history for single task deletions and batched agent plan applications.
/// </summary>
public interface IUndoService
{
    bool CanUndo { get; }

    int Count { get; }

    UndoBatch? PeekLatest { get; }

    event EventHandler? StateChanged;

    void Push(UndoBatch batch);

    Task<UndoBatch?> UndoLatestAsync(CancellationToken cancellationToken = default);

    void Clear();
}
