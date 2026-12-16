using TodoAgent.Domain.Abstractions;

namespace TodoAgent.Domain.Undo;

/// <summary>
/// In-memory bounded undo stack backed by transactional repository restoration.
/// </summary>
public sealed class UndoService : IUndoService, IDisposable
{
    private readonly ITodoRepository _repository;
    private readonly int _maxCapacity;
    private readonly LinkedList<UndoBatch> _history = new();
    private readonly object _sync = new();
    private readonly SemaphoreSlim _undoGate = new(1, 1);

    public UndoService(ITodoRepository repository, int maxCapacity = 30)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCapacity, 1);

        _repository = repository;
        _maxCapacity = maxCapacity;
    }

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
            while (_history.Count > _maxCapacity)
            {
                _history.RemoveFirst();
            }
        }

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

            await _repository.RestoreUndoBatchAsync(latest, cancellationToken).ConfigureAwait(false);

            lock (_sync)
            {
                if (_history.Last is not null && ReferenceEquals(_history.Last.Value, latest))
                {
                    _history.RemoveLast();
                }
            }

            StateChanged?.Invoke(this, EventArgs.Empty);
            return latest;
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
            hadItems = _history.Count > 0;
            _history.Clear();
        }

        if (hadItems)
        {
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public void Dispose()
    {
        _undoGate.Dispose();
    }
}
