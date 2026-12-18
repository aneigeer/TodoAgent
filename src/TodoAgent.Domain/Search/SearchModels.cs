using TodoAgent.Domain.Models;

namespace TodoAgent.Domain.Search;

/// <summary>
/// Produces L2-normalized dense text vectors (either via a remote neural embedding API
/// or via the offline char/word n-gram feature-hashing fallback).
/// </summary>
public interface IEmbeddingProvider
{
    string ModelName { get; }

    int Dimensions { get; }

    /// <summary>
    /// True for zero-network local providers; false for remote HTTP embedding APIs whose indexing
    /// should run asynchronously off the search hot path.
    /// </summary>
    bool IsLocalFast => true;

    Task<float[]> EmbedAsync(string text, CancellationToken cancellationToken = default);

    async Task<IReadOnlyList<float[]>> EmbedBatchAsync(
        IReadOnlyList<string> texts,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(texts);
        var results = new float[texts.Count][];
        for (var i = 0; i < texts.Count; i++)
        {
            results[i] = await EmbedAsync(texts[i], cancellationToken).ConfigureAwait(false);
        }

        return results;
    }
}

public enum HybridSearchMode
{
    Hybrid = 0,
    LexicalOnly = 1,
    VectorOnly = 2,
}

public sealed record HybridSearchHit(
    TodoItem Task,
    double Score,
    double? LexicalScore,
    double? VectorScore,
    string MatchReason);

/// <summary>
/// Combines FTS5 BM25 lexical search with dense vector similarity via Reciprocal Rank Fusion (RRF) and reranking.
/// </summary>
public interface IHybridSearchService
{
    Task<IReadOnlyList<HybridSearchHit>> SearchHybridAsync(
        string query,
        int limit = 10,
        bool includeArchived = false,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<HybridSearchHit>> SearchAsync(
        string query,
        HybridSearchMode mode,
        int limit = 10,
        bool includeArchived = false,
        CancellationToken cancellationToken = default) =>
        SearchHybridAsync(query, limit, includeArchived, cancellationToken);
}
