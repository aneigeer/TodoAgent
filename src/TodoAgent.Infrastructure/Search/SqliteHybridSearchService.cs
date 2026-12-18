using System.Collections.Concurrent;
using System.Runtime.InteropServices;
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
/// Local-first Hybrid Search engine combining SQLite FTS5 BM25 lexical retrieval
/// (trigram for >=3-char tokens + indexed CJK/short-token bigram FTS5 for 2-char Chinese &amp; mixed queries)
/// with an in-memory per-model dense vector cache backed by SQLite <c>todo_embeddings</c>.
/// - Searches all eligible tasks (no silent 500-task cutoff) and only hydrates top-K winners.
/// - Decouples remote embedding API calls and SQLite vector writes off the search read hot path
///   via a bounded background <see cref="Channel{T}"/> indexer.
/// </summary>
public sealed class SqliteHybridSearchService : IHybridSearchService, IDisposable
{
    private const double RrfK = 60.0;
    private const double LexicalWeight = 1.05;
    private const double VectorWeight = 1.0;
    private const double MinVectorSimilarityThreshold = 0.22;

    private readonly SqliteTodoRepository _repository;
    private readonly IEmbeddingProvider _embeddingProvider;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger? _logger;
    private readonly ConcurrentDictionary<string, ModelVectorCache> _cachesByModel = new(StringComparer.Ordinal);
    private readonly Channel<BackgroundIndexBatch> _indexQueue;
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly Task _backgroundWorker;
    private bool _disposed;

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
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
        });
        _backgroundWorker = Task.Run(RunBackgroundIndexerAsync);
    }

    public Task<IReadOnlyList<HybridSearchHit>> SearchHybridAsync(
        string query,
        int limit = 10,
        bool includeArchived = false,
        CancellationToken cancellationToken = default) =>
        SearchAsync(query, HybridSearchMode.Hybrid, limit, includeArchived, cancellationToken);

    /// <summary>
    /// Explicitly warms and persists all missing/stale task embeddings for the active model
    /// (useful on startup, CLI evaluation, or after switching embedding models).
    /// </summary>
    public async Task<int> WarmIndexAsync(bool includeArchived = false, CancellationToken cancellationToken = default)
    {
        var modelName = _embeddingProvider.ModelName;
        var cache = await GetOrHydrateModelCacheAsync(modelName, cancellationToken).ConfigureAwait(false);
        var headers = await _repository.ListTaskIndexHeadersAsync(includeArchived, cancellationToken).ConfigureAwait(false);
        var missing = CollectMissingEntries(headers, cache);
        if (missing.Count == 0)
        {
            return 0;
        }

        await IndexEntriesAsync(modelName, cache, missing, cancellationToken).ConfigureAwait(false);
        return missing.Count;
    }

    public async Task<IReadOnlyList<HybridSearchHit>> SearchAsync(
        string query,
        HybridSearchMode mode,
        int limit = 10,
        bool includeArchived = false,
        CancellationToken cancellationToken = default)
    {
        var validatedLimit = DomainRules.ValidateQueryLimit(limit);
        var normalizedQuery = query?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(normalizedQuery))
        {
            var recent = await _repository.SearchAsync(string.Empty, validatedLimit, includeArchived, cancellationToken)
                .ConfigureAwait(false);
            return recent.Select(t => new HybridSearchHit(t, 1.0, null, null, "recent")).ToList();
        }

        var candidateDepth = Math.Clamp(validatedLimit * 4, 20, 100);

        // 1. Lexical branch: SQLite FTS5 BM25 (trigram or CJK/short-token bigram FTS5).
        IReadOnlyList<TodoItem> lexicalHits = [];
        var lexicalRank = new Dictionary<Guid, int>();
        if (mode is HybridSearchMode.Hybrid or HybridSearchMode.LexicalOnly)
        {
            lexicalHits = await _repository
                .SearchAsync(normalizedQuery, candidateDepth, includeArchived, cancellationToken)
                .ConfigureAwait(false);

            for (var i = 0; i < lexicalHits.Count; i++)
            {
                lexicalRank[lexicalHits[i].Id] = i + 1;
            }
        }

        if (mode == HybridSearchMode.LexicalOnly)
        {
            return lexicalHits
                .Take(validatedLimit)
                .Select((t, idx) => new HybridSearchHit(
                    Task: t,
                    Score: Math.Round(1.0 / (RrfK + idx + 1), 6),
                    LexicalScore: Math.Round(1.0 / (idx + 1), 4),
                    VectorScore: null,
                    MatchReason: "lexical-bm25"))
                .ToList();
        }

        // 2. Vector branch: unbounded header scan + warm in-memory per-model vector cache (zero per-query BLOB deserialization).
        var vectorScoredIds = new List<(Guid TaskId, double Similarity)>();
        var vectorRank = new Dictionary<Guid, (int Rank, double Similarity)>();
        try
        {
            var modelName = _embeddingProvider.ModelName;
            var cache = await GetOrHydrateModelCacheAsync(modelName, cancellationToken).ConfigureAwait(false);
            var headers = await _repository
                .ListTaskIndexHeadersAsync(includeArchived, cancellationToken)
                .ConfigureAwait(false);

            var missing = CollectMissingEntries(headers, cache);
            if (missing.Count > 0)
            {
                if (_embeddingProvider.IsLocalFast)
                {
                    // Local offline feature-hash computes in <1ms; populate in-memory immediately and persist async off the hot path.
                    var localTexts = missing.Select(m => m.DocumentText).ToList();
                    var localVectors = await _embeddingProvider
                        .EmbedBatchAsync(localTexts, cancellationToken)
                        .ConfigureAwait(false);

                    var toPersist = new List<(Guid TaskId, string ContentHash, float[] Vector)>(missing.Count);
                    for (var i = 0; i < missing.Count; i++)
                    {
                        cache.Entries[missing[i].TaskId] = (missing[i].ContentHash, localVectors[i]);
                        toPersist.Add((missing[i].TaskId, missing[i].ContentHash, localVectors[i]));
                    }

                    // Persist in background so search hot path performs zero SQLite writes.
                    _indexQueue.Writer.TryWrite(new BackgroundIndexBatch(modelName, cache, MissingToEmbed: null, PrecomputedToPersist: toPersist));
                }
                else
                {
                    // Remote HTTP embedding provider: NEVER block read path on remote batch calls or SQLite write locks.
                    _indexQueue.Writer.TryWrite(new BackgroundIndexBatch(modelName, cache, MissingToEmbed: missing, PrecomputedToPersist: null));
                }
            }

            if (cache.Entries.Count > 0)
            {
                var queryVector = await _embeddingProvider.EmbedAsync(normalizedQuery, cancellationToken).ConfigureAwait(false);
                foreach (var header in headers)
                {
                    if (!cache.Entries.TryGetValue(header.Id, out var entry) || entry.Vector.Length == 0)
                    {
                        continue;
                    }

                    var sim = LocalHashEmbeddingProvider.CosineSimilarity(queryVector, entry.Vector);
                    if (sim >= MinVectorSimilarityThreshold)
                    {
                        vectorScoredIds.Add((header.Id, sim));
                    }
                }

                vectorScoredIds.Sort((a, b) => b.Similarity.CompareTo(a.Similarity));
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

        // Hydrate ONLY the top candidate winners (never loading all N full TodoItems + subtasks into memory).
        var tasksById = new Dictionary<Guid, TodoItem>(lexicalHits.Count + vectorRank.Count);
        foreach (var t in lexicalHits)
        {
            tasksById[t.Id] = t;
        }

        var missingHydrationIds = vectorRank.Keys.Where(id => !tasksById.ContainsKey(id)).ToList();
        if (missingHydrationIds.Count > 0)
        {
            var hydrated = await _repository.GetByIdsAsync(missingHydrationIds, cancellationToken).ConfigureAwait(false);
            foreach (var t in hydrated)
            {
                tasksById[t.Id] = t;
            }
        }

        if (mode == HybridSearchMode.VectorOnly)
        {
            var vecOnly = new List<HybridSearchHit>(Math.Min(validatedLimit, vectorScoredIds.Count));
            foreach (var (taskId, similarity) in vectorScoredIds)
            {
                if (tasksById.TryGetValue(taskId, out var task))
                {
                    vecOnly.Add(new HybridSearchHit(
                        Task: task,
                        Score: Math.Round(similarity, 6),
                        LexicalScore: null,
                        VectorScore: Math.Round(similarity, 4),
                        MatchReason: "vector-only"));
                    if (vecOnly.Count >= validatedLimit)
                    {
                        break;
                    }
                }
            }

            return vecOnly;
        }

        // 3. Reciprocal Rank Fusion (RRF) + lightweight domain reranker.
        var fused = new List<HybridSearchHit>(tasksById.Count);
        foreach (var (id, task) in tasksById)
        {
            var hasLex = lexicalRank.TryGetValue(id, out var lRank);
            var hasVec = vectorRank.TryGetValue(id, out var vInfo);

            var rrfScore = 0.0;
            if (hasLex) rrfScore += LexicalWeight / (RrfK + lRank);
            if (hasVec) rrfScore += VectorWeight / (RrfK + vInfo.Rank);

            var rerankBoost = 0.0;
            if (task.Title.Contains(normalizedQuery, StringComparison.OrdinalIgnoreCase))
            {
                rerankBoost += 0.010;
            }

            if (task.Tags.Any(tag => tag.Equals(normalizedQuery.TrimStart('#'), StringComparison.OrdinalIgnoreCase)))
            {
                rerankBoost += 0.008;
            }

            if (hasVec)
            {
                rerankBoost += vInfo.Similarity * 0.012;
            }

            if (task.IsActive)
            {
                rerankBoost += 0.001 + ((int)task.Priority * 0.0002);
            }

            var reason = (hasLex, hasVec) switch
            {
                (true, true) => "hybrid(bm25+vector)",
                (true, false) => "lexical-bm25",
                _ => "vector-fallback",
            };

            fused.Add(new HybridSearchHit(
                Task: task,
                Score: Math.Round(rrfScore + rerankBoost, 6),
                LexicalScore: hasLex ? Math.Round(1.0 / lRank, 4) : null,
                VectorScore: hasVec ? Math.Round(vInfo.Similarity, 4) : null,
                MatchReason: reason));
        }

        fused.Sort((a, b) => b.Score.CompareTo(a.Score));
        return fused.Take(validatedLimit).ToList();
    }

    internal static byte[] SerializeFloatArray(float[] vector)
    {
        var bytes = new byte[vector.Length * sizeof(float)];
        MemoryMarshal.AsBytes(vector.AsSpan()).CopyTo(bytes);
        return bytes;
    }

    internal static float[] DeserializeFloatArray(byte[] bytes)
    {
        if (bytes.Length == 0 || bytes.Length % sizeof(float) != 0)
        {
            return [];
        }

        var vector = new float[bytes.Length / sizeof(float)];
        MemoryMarshal.Cast<byte, float>(bytes).CopyTo(vector);
        return vector;
    }

    private async Task<ModelVectorCache> GetOrHydrateModelCacheAsync(
        string modelName,
        CancellationToken cancellationToken)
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

            var persisted = await _repository
                .LoadTaskEmbeddingsAsync(modelName, cancellationToken)
                .ConfigureAwait(false);
            foreach (var (taskId, entry) in persisted)
            {
                cache.Entries[taskId] = entry;
            }

            cache.IsHydrated = true;
            return cache;
        }
        finally
        {
            cache.InitGate.Release();
        }
    }

    private static List<PendingEmbeddingItem> CollectMissingEntries(
        IReadOnlyList<SqliteTodoTaskStore.TaskSearchIndexHeader> headers,
        ModelVectorCache cache)
    {
        var missing = new List<PendingEmbeddingItem>();
        foreach (var header in headers)
        {
            var docText = BuildDocumentText(header);
            var contentHash = ComputeContentHash(docText);
            if (!cache.Entries.TryGetValue(header.Id, out var cached)
                || !string.Equals(cached.ContentHash, contentHash, StringComparison.Ordinal)
                || cached.Vector.Length == 0)
            {
                missing.Add(new PendingEmbeddingItem(header.Id, docText, contentHash));
            }
        }

        return missing;
    }

    private async Task IndexEntriesAsync(
        string modelName,
        ModelVectorCache cache,
        IReadOnlyList<PendingEmbeddingItem> items,
        CancellationToken cancellationToken)
    {
        var texts = items.Select(i => i.DocumentText).ToList();
        var vectors = await _embeddingProvider.EmbedBatchAsync(texts, cancellationToken).ConfigureAwait(false);

        var toUpsert = new List<(Guid TaskId, string ContentHash, float[] Vector)>(items.Count);
        for (var i = 0; i < items.Count; i++)
        {
            cache.Entries[items[i].TaskId] = (items[i].ContentHash, vectors[i]);
            toUpsert.Add((items[i].TaskId, items[i].ContentHash, vectors[i]));
        }

        await _repository
            .UpsertTaskEmbeddingsAsync(modelName, toUpsert, _timeProvider.GetUtcNow(), cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task RunBackgroundIndexerAsync()
    {
        try
        {
            await foreach (var batch in _indexQueue.Reader.ReadAllAsync(_shutdownCts.Token).ConfigureAwait(false))
            {
                try
                {
                    if (batch.PrecomputedToPersist is { Count: > 0 })
                    {
                        await _repository
                            .UpsertTaskEmbeddingsAsync(batch.ModelName, batch.PrecomputedToPersist, _timeProvider.GetUtcNow(), _shutdownCts.Token)
                            .ConfigureAwait(false);
                    }
                    else if (batch.MissingToEmbed is { Count: > 0 })
                    {
                        await IndexEntriesAsync(batch.ModelName, batch.Cache, batch.MissingToEmbed, _shutdownCts.Token)
                            .ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (_shutdownCts.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger?.Warning(ex, "Background embedding indexing batch failed for model {Model}.", batch.ModelName);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
    }

    private static string BuildDocumentText(SqliteTodoTaskStore.TaskSearchIndexHeader header)
    {
        var sb = new StringBuilder(header.Title.Length + header.TagsText.Length + 64);
        sb.Append(header.Title);
        if (!string.IsNullOrWhiteSpace(header.TagsText))
        {
            sb.Append(' ');
            sb.Append(header.TagsText);
        }

        if (!string.IsNullOrWhiteSpace(header.Notes))
        {
            sb.Append(' ');
            sb.Append(header.Notes.Length > 1000 ? header.Notes[..1000] : header.Notes);
        }

        return sb.ToString();
    }

    private static string ComputeContentHash(string text)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _indexQueue.Writer.TryComplete();
        _shutdownCts.Cancel();
        _shutdownCts.Dispose();
        foreach (var cache in _cachesByModel.Values)
        {
            cache.InitGate.Dispose();
        }
    }

    private sealed class ModelVectorCache
    {
        public SemaphoreSlim InitGate { get; } = new(1, 1);
        public volatile bool IsHydrated;
        public ConcurrentDictionary<Guid, (string ContentHash, float[] Vector)> Entries { get; } = new();
    }

    private sealed record PendingEmbeddingItem(Guid TaskId, string DocumentText, string ContentHash);

    private sealed record BackgroundIndexBatch(
        string ModelName,
        ModelVectorCache Cache,
        IReadOnlyList<PendingEmbeddingItem>? MissingToEmbed,
        IReadOnlyList<(Guid TaskId, string ContentHash, float[] Vector)>? PrecomputedToPersist);
}
