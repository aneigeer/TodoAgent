using TodoAgent.Domain.Abstractions;
using TodoAgent.Domain.Models;

namespace TodoAgent.Domain.Undo;

/// <summary>
/// Bounded Undo/Redo stack backed by transactional repository restoration,
/// optimistic concurrency protection, and optional persistent history.
/// </summary>
public sealed class UndoService : IUndoService, IDisposable
{
    private readonly ITodoRepository _repository;
    private readonly IUndoHistoryStore? _historyStore;
    private readonly Action<Exception>? _onPersistenceError;
    private readonly int _maxCapacity;
    private readonly LinkedList<UndoBatch> _history = new();
    private readonly LinkedList<UndoBatch> _redoHistory = new();
    private readonly object _sync = new();
    private readonly SemaphoreSlim _undoGate = new(1, 1);

    public UndoService(
        ITodoRepository repository,
        int maxCapacity = 30,
        IUndoHistoryStore? historyStore = null,
        Action<Exception>? onPersistenceError = null)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCapacity, 1);

        _repository = repository;
        _historyStore = historyStore ?? repository as IUndoHistoryStore;
        _onPersistenceError = onPersistenceError;
        _maxCapacity = maxCapacity;
    }

    public event EventHandler<Exception>? PersistenceFailed;

    public bool CanUndo
    {
        get
        {
            lock (_sync)
            {
                return _history.Count > 0;
            }
        }
    }

    public bool CanRedo
    {
        get
        {
            lock (_sync)
            {
                return _redoHistory.Count > 0;
            }
        }
    }

    public int Count
    {
        get
        {
            lock (_sync)
            {
                return _history.Count;
            }
        }
    }

    public int RedoCount
    {
        get
        {
            lock (_sync)
            {
                return _redoHistory.Count;
            }
        }
    }

    public UndoBatch? PeekLatest
    {
        get
        {
            lock (_sync)
            {
                return _history.Last?.Value;
            }
        }
    }

    public event EventHandler? StateChanged;

    public async Task LoadPersistedHistoryAsync(CancellationToken cancellationToken = default)
    {
        if (_historyStore is null)
        {
            return;
        }

        await _undoGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var (undoStack, redoStack) = await _historyStore.LoadUndoHistoryAsync(cancellationToken).ConfigureAwait(false);
            lock (_sync)
            {
                _history.Clear();
                foreach (var b in undoStack.TakeLast(_maxCapacity))
                {
                    if (!b.IsEmpty)
                    {
                        _history.AddLast(b);
                    }
                }

                _redoHistory.Clear();
                foreach (var b in redoStack.TakeLast(_maxCapacity))
                {
                    if (!b.IsEmpty)
                    {
                        _redoHistory.AddLast(b);
                    }
                }
            }

            StateChanged?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            _undoGate.Release();
        }
    }

    public void Push(UndoBatch batch)
    {
        ArgumentNullException.ThrowIfNull(batch);
        if (batch.IsEmpty)
        {
            return;
        }

        lock (_sync)
        {
            _history.AddLast(batch);
            _redoHistory.Clear();
            while (_history.Count > _maxCapacity)
            {
                _history.RemoveFirst();
            }
        }

        PersistSnapshotBestEffort();
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task<UndoBatch?> UndoLatestAsync(CancellationToken cancellationToken = default)
    {
        await _undoGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            UndoBatch? latest;
            lock (_sync)
            {
                latest = _history.Last?.Value;
            }

            if (latest is null)
            {
                return null;
            }

            var inverseForRedo = await BuildInverseBatchAsync(latest, $"Redo: {latest.Description}", cancellationToken)
                .ConfigureAwait(false);

            await _repository.RestoreUndoBatchAsync(latest, cancellationToken).ConfigureAwait(false);

            lock (_sync)
            {
                if (_history.Last is not null && ReferenceEquals(_history.Last.Value, latest))
                {
                    _history.RemoveLast();
                }

                if (!inverseForRedo.IsEmpty)
                {
                    _redoHistory.AddLast(inverseForRedo);
                    while (_redoHistory.Count > _maxCapacity)
                    {
                        _redoHistory.RemoveFirst();
                    }
                }
            }

            await PersistSnapshotAsync(cancellationToken).ConfigureAwait(false);
            StateChanged?.Invoke(this, EventArgs.Empty);
            return latest;
        }
        finally
        {
            _undoGate.Release();
        }
    }

    public async Task<UndoBatch?> RedoLatestAsync(CancellationToken cancellationToken = default)
    {
        await _undoGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            UndoBatch? redoBatch;
            lock (_sync)
            {
                redoBatch = _redoHistory.Last?.Value;
            }

            if (redoBatch is null)
            {
                return null;
            }

            var inverseForUndo = await BuildInverseBatchAsync(redoBatch, redoBatch.Description, cancellationToken)
                .ConfigureAwait(false);

            await _repository.RestoreUndoBatchAsync(redoBatch, cancellationToken).ConfigureAwait(false);

            lock (_sync)
            {
                if (_redoHistory.Last is not null && ReferenceEquals(_redoHistory.Last.Value, redoBatch))
                {
                    _redoHistory.RemoveLast();
                }

                if (!inverseForUndo.IsEmpty)
                {
                    _history.AddLast(inverseForUndo);
                    while (_history.Count > _maxCapacity)
                    {
                        _history.RemoveFirst();
                    }
                }
            }

            await PersistSnapshotAsync(cancellationToken).ConfigureAwait(false);
            StateChanged?.Invoke(this, EventArgs.Empty);
            return redoBatch;
        }
        finally
        {
            _undoGate.Release();
        }
    }

    public void Clear()
    {
        bool hadItems;
        lock (_sync)
        {
            hadItems = _history.Count > 0 || _redoHistory.Count > 0;
            _history.Clear();
            _redoHistory.Clear();
        }

        if (hadItems)
        {
            PersistSnapshotBestEffort();
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public void Dispose()
    {
        _undoGate.Dispose();
    }

    private async Task<UndoBatch> BuildInverseBatchAsync(
        UndoBatch batchToApply,
        string description,
        CancellationToken cancellationToken)
    {
        var idsToLookup = batchToApply.CreatedTaskIds
            .Concat(batchToApply.PreviousStates.Select(p => p.Id))
            .Distinct()
            .ToList();

        var existingMap = idsToLookup.Count == 0
            ? new Dictionary<Guid, TodoItem>()
            : (await _repository.GetByIdsAsync(idsToLookup, cancellationToken).ConfigureAwait(false))
                .ToDictionary(i => i.Id);

        var currentStatesToRestoreLater = new List<TodoItem>();
        var idsToDeleteLater = new List<Guid>();
        var expectedAfterApply = new Dictionary<Guid, DateTimeOffset>();

        // Tasks that will be deleted by batchToApply must be re-created on inverse.
        foreach (var createdId in batchToApply.CreatedTaskIds)
        {
            if (existingMap.TryGetValue(createdId, out var existing))
            {
                currentStatesToRestoreLater.Add(existing.Clone());
            }
        }

        // Tasks that will be restored/inserted by batchToApply:
        foreach (var prev in batchToApply.PreviousStates)
        {
            expectedAfterApply[prev.Id] = prev.UpdatedAt;
            if (existingMap.TryGetValue(prev.Id, out var current))
            {
                currentStatesToRestoreLater.Add(current.Clone());
            }
            else
            {
                // Task didn't exist before restore (e.g., undoing a deletion) -> inverse deletes it again.
                idsToDeleteLater.Add(prev.Id);
            }
        }

        return UndoBatch.Create(
            description,
            DateTimeOffset.UtcNow,
            previousStates: currentStatesToRestoreLater,
            createdTaskIds: idsToDeleteLater,
            expectedCurrentUpdatedAt: expectedAfterApply);
    }

    private void PersistSnapshotBestEffort()
    {
        if (_historyStore is null)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await PersistSnapshotAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _onPersistenceError?.Invoke(ex);
                PersistenceFailed?.Invoke(this, ex);
            }
        });
    }

    private async Task PersistSnapshotAsync(CancellationToken cancellationToken)
    {
        if (_historyStore is null)
        {
            return;
        }

        List<UndoBatch> undoCopy;
        List<UndoBatch> redoCopy;
        lock (_sync)
        {
            undoCopy = [.. _history];
            redoCopy = [.. _redoHistory];
        }

        await _historyStore.SaveUndoHistoryAsync(undoCopy, redoCopy, cancellationToken).ConfigureAwait(false);
    }
}
