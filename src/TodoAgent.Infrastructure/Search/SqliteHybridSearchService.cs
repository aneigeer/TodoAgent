using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Serilog;
using TodoAgent.Domain.Models;
using TodoAgent.Domain.Search;
using TodoAgent.Domain.Validation;
using TodoAgent.Infrastructure.Persistence;

namespace TodoAgent.Infrastructure.Search;

/// <summary>
/// Local-first hybrid search engine combining SQLite FTS5 BM25 lexical retrieval
/// (trigram index plus CJK/short-token bigram index) with a per-model in-memory vector cache
/// backed by <c>todo_embeddings</c> and incremental SQLite change tracking.
/// Remote embedding batches run asynchronously via a bounded background <see cref="Channel{T}"/>.
/// </summary>
public sealed class SqliteHybridSearchService : IHybridSearchService, IDisposable, IAsyncDisposable
{
    private const double MinVectorSimilarityThreshold = 0.22;

    private readonly SqliteTodoRepository _repository;
    private readonly IEmbeddingProvider _embeddingProvider;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger? _logger;
    private readonly ConcurrentDictionary<string, ModelVectorCache> _cachesByModel = new(StringComparer.Ordinal);
    private readonly Channel<BackgroundIndexBatch> _indexQueue;
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly Task _backgroundWorker;
    private readonly SemaphoreSlim _documentGate = new(1, 1);
    private ImmutableDictionary<Guid, IndexDocument> _documents = ImmutableDictionary<Guid, IndexDocument>.Empty;
    private long? _documentRevision;
    private int _disposed;

    public SqliteHybridSearchService(
        SqliteTodoRepository repository,
        IEmbeddingProvider? embeddingProvider = null,
        TimeProvider? timeProvider = null,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(repository);
        _repository = repository;
        _embeddingProvider = embeddingProvider ?? new LocalHashEmbeddingProvider();
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger;

        _indexQueue = Channel.CreateBounded<BackgroundIndexBatch>(new BoundedChannelOptions(64)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
        });
        _backgroundWorker = Task.Run(RunBackgroundIndexerAsync);
    }

    public Task<IReadOnlyList<HybridSearchHit>> SearchHybridAsync(
        string query, int limit = 10, bool includeArchived = false, CancellationToken cancellationToken = default) =>
        SearchAsync(query, HybridSearchMode.Hybrid, limit, includeArchived, cancellationToken);

    public async Task<int> WarmIndexAsync(bool includeArchived = false, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var provider = GetActiveProvider();
        var cache = await GetOrHydrateModelCacheAsync(provider.ModelName, cancellationToken).ConfigureAwait(false);
        var snapshot = await ReadDocumentSnapshotAsync(cancellationToken).ConfigureAwait(false);
        return await IndexMissingAsync(provider, cache, snapshot, includeArchived, persist: true, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<HybridSearchHit>> SearchAsync(
        string query, HybridSearchMode mode, int limit = 10, bool includeArchived = false, CancellationToken cancellationToken = default)
    {
        var validatedLimit = DomainRules.ValidateQueryLimit(limit);
        var normalizedQuery = query?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(normalizedQuery))
        {
            var recent = await _repository.SearchAsync(string.Empty, validatedLimit, includeArchived, cancellationToken).ConfigureAwait(false);
            return recent.Select(t => new HybridSearchHit(t, 1.0, null, null, "recent")).ToList();
        }

        var candidateDepth = Math.Clamp(validatedLimit * 4, 20, 100);

        IReadOnlyList<TodoItem> lexicalHits = [];
        var lexicalRank = new Dictionary<Guid, int>();
        if (mode is HybridSearchMode.Hybrid or HybridSearchMode.LexicalOnly)
        {
            lexicalHits = await _repository.SearchAsync(normalizedQuery, candidateDepth, includeArchived, cancellationToken).ConfigureAwait(false);
            for (var i = 0; i < lexicalHits.Count; i++)
            {
                lexicalRank[lexicalHits[i].Id] = i + 1;
            }
        }

        if (mode == HybridSearchMode.LexicalOnly)
        {
            return lexicalHits.Take(validatedLimit)
                .Select((t, idx) => new HybridSearchHit(
                    t, Math.Round(1.0 / (HybridSearchMath.RrfK + idx + 1), 6), Math.Round(1.0 / (idx + 1), 4), null, "lexical-bm25"))
                .ToList();
        }

        var (vectorScoredIds, vectorRank) = await ScoreVectorCandidatesAsync(
            normalizedQuery, mode, candidateDepth, includeArchived, cancellationToken).ConfigureAwait(false);

        var tasksById = await HydrateCandidatesAsync(lexicalHits, vectorRank.Keys, cancellationToken).ConfigureAwait(false);
        if (mode == HybridSearchMode.VectorOnly)
        {
            return vectorScoredIds
                .Where(item => tasksById.TryGetValue(item.TaskId, out var task) && (includeArchived || task.Status != TodoStatus.Archived))
                .Take(validatedLimit)
                .Select(item => new HybridSearchHit(
                    tasksById[item.TaskId], Math.Round(item.Similarity, 6), null, Math.Round(item.Similarity, 4), "vector-only"))
                .ToList();
        }

        return HybridSearchMath.FuseAndRerank(tasksById, lexicalRank, vectorRank, normalizedQuery, includeArchived, validatedLimit);
    }

    internal static byte[] SerializeFloatArray(float[] vector) => HybridSearchMath.SerializeFloatArray(vector);

    internal static float[] DeserializeFloatArray(byte[] bytes) => HybridSearchMath.DeserializeFloatArray(bytes);

    private async Task<(List<(Guid TaskId, double Similarity)> Scored, Dictionary<Guid, (int Rank, double Similarity)> RankMap)>
        ScoreVectorCandidatesAsync(
            string normalizedQuery, HybridSearchMode mode, int candidateDepth, bool includeArchived, CancellationToken cancellationToken)
    {
        var vectorScoredIds = new List<(Guid TaskId, double Similarity)>();
        var vectorRank = new Dictionary<Guid, (int Rank, double Similarity)>();
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            var provider = GetActiveProvider();
            var cache = await GetOrHydrateModelCacheAsync(provider.ModelName, cancellationToken).ConfigureAwait(false);
            var snapshot = await ReadDocumentSnapshotAsync(cancellationToken).ConfigureAwait(false);
            if (provider.IsLocalFast)
            {
                await IndexMissingAsync(provider, cache, snapshot, includeArchived, persist: false, cancellationToken).ConfigureAwait(false);
            }
            else if (Interlocked.Read(ref cache.LastIndexedRevision) != snapshot.Revision || (includeArchived && !cache.IncludesArchived))
            {
                if (Interlocked.CompareExchange(ref cache.IndexQueued, 1, 0) == 0
                    && !_indexQueue.Writer.TryWrite(new BackgroundIndexBatch(provider, cache, includeArchived, null)))
                {
                    Volatile.Write(ref cache.IndexQueued, 0);
                    _logger?.Debug("Embedding queue saturated for {Model}; a later search can reschedule indexing.", provider.ModelName);
                }
            }

            if (cache.Entries.Count > 0)
            {
                var queryVector = HybridSearchMath.NormalizeVector(await provider.EmbedAsync(normalizedQuery, cancellationToken).ConfigureAwait(false));
                var candidates = new PriorityQueue<(Guid TaskId, double Similarity), double>();
                foreach (var (id, document) in snapshot.Documents)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if ((!includeArchived && document.Status == TodoStatus.Archived)
                        || !cache.Entries.TryGetValue(id, out var entry) || entry.ContentHash != document.ContentHash)
                    {
                        continue;
                    }

                    var sim = HybridSearchMath.DotProduct(queryVector, entry.Vector);
                    if (sim >= MinVectorSimilarityThreshold)
                    {
                        candidates.Enqueue((id, sim), sim);
                        if (candidates.Count > candidateDepth)
                        {
                            candidates.Dequeue();
                        }
                    }
                }

                while (candidates.TryDequeue(out var candidate, out _))
                {
                    vectorScoredIds.Add(candidate);
                }

                vectorScoredIds.Reverse();
                for (var i = 0; i < Math.Min(vectorScoredIds.Count, candidateDepth); i++)
                {
                    vectorRank[vectorScoredIds[i].TaskId] = (i + 1, vectorScoredIds[i].Similarity);
                }
            }
        }
        catch (Exception ex) when (mode == HybridSearchMode.Hybrid && ex is not OperationCanceledException)
        {
            _logger?.Warning(ex, "Hybrid search vector branch failed for model {Model}; degrading to BM25-only results.", _embeddingProvider.ModelName);
        }

        return (vectorScoredIds, vectorRank);
    }

    private async Task<Dictionary<Guid, TodoItem>> HydrateCandidatesAsync(
        IReadOnlyList<TodoItem> lexicalHits, IEnumerable<Guid> vectorIds, CancellationToken cancellationToken)
    {
        var tasksById = lexicalHits.ToDictionary(t => t.Id);
        var missingIds = vectorIds.Where(id => !tasksById.ContainsKey(id)).ToList();
        if (missingIds.Count > 0)
        {
            foreach (var task in await _repository.GetByIdsAsync(missingIds, cancellationToken).ConfigureAwait(false))
            {
                tasksById[task.Id] = task;
            }
        }

        return tasksById;
    }

    private async Task<ModelVectorCache> GetOrHydrateModelCacheAsync(string modelName, CancellationToken cancellationToken)
    {
        var cache = _cachesByModel.GetOrAdd(modelName, _ => new ModelVectorCache());
        if (cache.IsHydrated)
        {
            return cache;
        }

        await cache.InitGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (cache.IsHydrated)
            {
                return cache;
            }

            var persisted = await _repository.LoadTaskEmbeddingsAsync(modelName, cancellationToken).ConfigureAwait(false);
            foreach (var (taskId, entry) in persisted)
            {
                cache.Entries[taskId] = (entry.ContentHash, HybridSearchMath.NormalizeVector(entry.Vector));
            }

            cache.IsHydrated = true;
            return cache;
        }
        finally
        {
            cache.InitGate.Release();
        }
    }

    private IEmbeddingProvider GetActiveProvider() =>
        _embeddingProvider is ConfigurableEmbeddingProvider configurable
            ? configurable.ResolveActiveProvider()
            : _embeddingProvider;

    private async Task<IndexSnapshot> ReadDocumentSnapshotAsync(CancellationToken cancellationToken)
    {
        await _documentGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var delta = await _repository.ReadSearchIndexDeltaAsync(_documentRevision, cancellationToken).ConfigureAwait(false);
            if (delta.Revision == _documentRevision)
            {
                return new IndexSnapshot(delta.Revision, _documents);
            }

            var next = (delta.FullSnapshot ? ImmutableDictionary<Guid, IndexDocument>.Empty : _documents).ToBuilder();
            foreach (var change in delta.Changes)
            {
                if (change.Title is null)
                {
                    next.Remove(change.Id);
                    continue;
                }

                var documentText = string.Join(' ', new[] { change.Title, change.TagsText, change.Notes }
                    .Where(static part => !string.IsNullOrWhiteSpace(part)));
                var contentHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(documentText))).ToLowerInvariant();
                next[change.Id] = new IndexDocument(change.Status, documentText, contentHash);
            }

            _documents = next.ToImmutable();
            _documentRevision = delta.Revision;
            return new IndexSnapshot(delta.Revision, _documents);
        }
        finally
        {
            _documentGate.Release();
        }
    }

    private async Task<int> IndexMissingAsync(
        IEmbeddingProvider provider, ModelVectorCache cache, IndexSnapshot snapshot,
        bool includeArchived, bool persist, CancellationToken cancellationToken)
    {
        await cache.IndexGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (snapshot.Revision < cache.LastIndexedRevision
                || (snapshot.Revision == cache.LastIndexedRevision && (!includeArchived || cache.IncludesArchived)))
            {
                return 0;
            }

            foreach (var id in cache.Entries.Keys)
            {
                if (!snapshot.Documents.ContainsKey(id))
                {
                    cache.Entries.TryRemove(id, out _);
                }
            }

            var missing = snapshot.Documents.Where(pair =>
                (includeArchived || pair.Value.Status != TodoStatus.Archived)
                && (!cache.Entries.TryGetValue(pair.Key, out var entry) || entry.ContentHash != pair.Value.ContentHash));
            var indexed = 0;
            foreach (var batch in missing.Chunk(64))
            {
                var vectors = await provider.EmbedBatchAsync(batch.Select(pair => pair.Value.Text).ToArray(), cancellationToken).ConfigureAwait(false);
                if (vectors.Count != batch.Length || vectors.Any(vector => vector.Length == 0 || vector.Any(value => !float.IsFinite(value))))
                {
                    throw new InvalidDataException("Embedding provider returned invalid vectors.");
                }

                var entries = new (Guid TaskId, string ContentHash, float[] Vector)[batch.Length];
                for (var i = 0; i < batch.Length; i++)
                {
                    var (id, document) = batch[i];
                    entries[i] = (id, document.ContentHash, HybridSearchMath.NormalizeVector(vectors[i]));
                }

                if (persist)
                {
                    await _repository.UpsertTaskEmbeddingsAsync(provider.ModelName, entries, _timeProvider.GetUtcNow(), cancellationToken).ConfigureAwait(false);
                }
                else if (!_indexQueue.Writer.TryWrite(new BackgroundIndexBatch(provider, cache, includeArchived, entries)))
                {
                    _logger?.Debug("Embedding queue saturated for {Model}; local vectors remain available in memory.", provider.ModelName);
                }

                foreach (var (id, hash, vector) in entries)
                {
                    cache.Entries[id] = (hash, vector);
                }

                indexed += entries.Length;
            }

            cache.IncludesArchived = includeArchived;
            Interlocked.Exchange(ref cache.LastIndexedRevision, snapshot.Revision);
            return indexed;
        }
        finally
        {
            cache.IndexGate.Release();
        }
    }

    private async Task RunBackgroundIndexerAsync()
    {
        var token = _shutdownCts.Token;
        try
        {
            await foreach (var batch in _indexQueue.Reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                try
                {
                    if (batch.Precomputed is { } entries)
                    {
                        await _repository.UpsertTaskEmbeddingsAsync(batch.Provider.ModelName, entries, _timeProvider.GetUtcNow(), token).ConfigureAwait(false);
                    }
                    else
                    {
                        var snapshot = await ReadDocumentSnapshotAsync(token).ConfigureAwait(false);
                        await IndexMissingAsync(batch.Provider, batch.Cache, snapshot, batch.IncludeArchived, persist: true, token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                catch (Exception ex) { _logger?.Warning(ex, "Background embedding indexing failed for {Model}.", batch.Provider.ModelName); }
                finally
                {
                    if (batch.Precomputed is null)
                    {
                        Volatile.Write(ref batch.Cache.IndexQueued, 0);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Normal shutdown.
        }
    }

    public async ValueTask DisposeAsync()
    {
        Dispose();
        await _backgroundWorker.ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _indexQueue.Writer.TryComplete();
        _shutdownCts.Cancel();
        _ = _backgroundWorker.ContinueWith(
            static (_, state) => ((CancellationTokenSource)state!).Dispose(), _shutdownCts,
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private sealed class ModelVectorCache
    {
        public SemaphoreSlim InitGate { get; } = new(1, 1);
        public SemaphoreSlim IndexGate { get; } = new(1, 1);
        public volatile bool IsHydrated;
        public volatile bool IncludesArchived;
        public long LastIndexedRevision = -1;
        public int IndexQueued;
        public ConcurrentDictionary<Guid, (string ContentHash, float[] Vector)> Entries { get; } = new();
    }

    private sealed record IndexDocument(TodoStatus Status, string Text, string ContentHash);
    private sealed record IndexSnapshot(long Revision, ImmutableDictionary<Guid, IndexDocument> Documents);
    private sealed record BackgroundIndexBatch(
        IEmbeddingProvider Provider, ModelVectorCache Cache, bool IncludeArchived,
        IReadOnlyList<(Guid TaskId, string ContentHash, float[] Vector)>? Precomputed);
}
