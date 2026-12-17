using TodoAgent.Domain.Models;

namespace TodoAgent.Domain.Search;

/// <summary>
/// Produces dense L2-normalized text embeddings for semantic vector retrieval.
/// </summary>
public interface IEmbeddingProvider
{
    string ModelName { get; }

    int Dimensions { get; }

    Task<float[]> EmbedAsync(string text, CancellationToken cancellationToken = default);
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
}
