using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Serilog;
using TodoAgent.Domain.Models;
using TodoAgent.Domain.Search;
using TodoAgent.Domain.Validation;
using TodoAgent.Infrastructure.Persistence;

namespace TodoAgent.Infrastructure.Search;

/// <summary>
/// Local-first Hybrid Search engine combining SQLite FTS5 BM25 lexical retrieval
/// and dense vector similarity (either remote neural embeddings or offline char/word n-gram feature hashing)
/// via Reciprocal Rank Fusion (RRF, k=60) + lightweight domain reranking.
/// </summary>
public sealed class SqliteHybridSearchService : IHybridSearchService
{
    private const double RrfK = 60.0;
    private const double LexicalWeight = 1.05;
    private const double VectorWeight = 1.0;
    private const double MinVectorSimilarityThreshold = 0.08;
    private const int DefaultCandidatePoolLimit = 500;

    private readonly SqliteTodoRepository _repository;
    private readonly IEmbeddingProvider _embeddingProvider;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger? _logger;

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
    }

    public Task<IReadOnlyList<HybridSearchHit>> SearchHybridAsync(
        string query,
        int limit = 10,
        bool includeArchived = false,
        CancellationToken cancellationToken = default) =>
        SearchAsync(query, HybridSearchMode.Hybrid, limit, includeArchived, cancellationToken);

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

        // 1. Lexical branch: SQLite FTS5 BM25 (or short-token LIKE fallback).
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

        // 2. Vector branch: SQL-filtered candidate pool + batched embedding refresh + cosine ranking.
        var vectorScored = new List<(TodoItem Task, double Similarity)>();
        var vectorRank = new Dictionary<Guid, (int Rank, double Similarity)>();
        try
        {
            var modelName = _embeddingProvider.ModelName;
            var eligibleTasks = await _repository
                .ListSearchCandidatesAsync(includeArchived, DefaultCandidatePoolLimit, cancellationToken)
                .ConfigureAwait(false);

            var existingEmbeddings = await _repository
                .LoadTaskEmbeddingsAsync(modelName, cancellationToken)
                .ConfigureAwait(false);

            var vectorsByTaskId = new Dictionary<Guid, float[]>(eligibleTasks.Count);
            var missingItems = new List<(TodoItem Task, string DocumentText, string ContentHash)>();

            foreach (var task in eligibleTasks)
            {
                var documentText = BuildDocumentText(task);
                var contentHash = ComputeContentHash(documentText);
                if (existingEmbeddings.TryGetValue(task.Id, out var cached)
                    && string.Equals(cached.ContentHash, contentHash, StringComparison.Ordinal)
                    && cached.Vector.Length > 0)
                {
                    vectorsByTaskId[task.Id] = cached.Vector;
                }
                else
                {
                    missingItems.Add((task, documentText, contentHash));
                }
            }

            if (missingItems.Count > 0)
            {
                var batchTexts = missingItems.Select(m => m.DocumentText).ToList();
                var batchVectors = await _embeddingProvider
                    .EmbedBatchAsync(batchTexts, cancellationToken)
                    .ConfigureAwait(false);

                var toUpsert = new List<(Guid TaskId, string ContentHash, float[] Vector)>(missingItems.Count);
                for (var i = 0; i < missingItems.Count; i++)
                {
                    var vec = batchVectors[i];
                    vectorsByTaskId[missingItems[i].Task.Id] = vec;
                    toUpsert.Add((missingItems[i].Task.Id, missingItems[i].ContentHash, vec));
                }

                await _repository
                    .UpsertTaskEmbeddingsAsync(modelName, toUpsert, _timeProvider.GetUtcNow(), cancellationToken)
                    .ConfigureAwait(false);
            }

            var queryVector = await _embeddingProvider.EmbedAsync(normalizedQuery, cancellationToken).ConfigureAwait(false);

            foreach (var task in eligibleTasks)
            {
                if (!vectorsByTaskId.TryGetValue(task.Id, out var taskVector))
                {
                    continue;
                }

                var sim = LocalHashEmbeddingProvider.CosineSimilarity(queryVector, taskVector);
                if (sim >= MinVectorSimilarityThreshold)
                {
                    vectorScored.Add((task, sim));
                }
            }

            vectorScored.Sort((a, b) => b.Similarity.CompareTo(a.Similarity));
            for (var i = 0; i < Math.Min(vectorScored.Count, candidateDepth); i++)
            {
                vectorRank[vectorScored[i].Task.Id] = (i + 1, vectorScored[i].Similarity);
            }
        }
        catch (Exception ex) when (mode == HybridSearchMode.Hybrid && ex is not OperationCanceledException)
        {
            // Graceful degradation: when a remote embedding API fails or times out, fall back to BM25 results.
            _logger?.Warning(ex, "Hybrid search vector branch failed for model {Model}; degrading to BM25-only results.", _embeddingProvider.ModelName);
        }

        if (mode == HybridSearchMode.VectorOnly)
        {
            return vectorScored
                .Take(validatedLimit)
                .Select((pair, idx) => new HybridSearchHit(
                    Task: pair.Task,
                    Score: Math.Round(pair.Similarity, 6),
                    LexicalScore: null,
                    VectorScore: Math.Round(pair.Similarity, 4),
                    MatchReason: "vector-only"))
                .ToList();
        }

        // 3. Reciprocal Rank Fusion (RRF) + lightweight domain reranker.
        var candidatesById = new Dictionary<Guid, TodoItem>();
        foreach (var t in lexicalHits) candidatesById[t.Id] = t;
        foreach (var (t, _) in vectorScored.Take(candidateDepth)) candidatesById[t.Id] = t;

        var fused = new List<HybridSearchHit>(candidatesById.Count);
        foreach (var (id, task) in candidatesById)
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

            // Reward high-confidence vector alignment smoothly so strong vector hits aren't drowned out.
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

    private static string BuildDocumentText(TodoItem task)
    {
        var sb = new StringBuilder();
        sb.Append(task.Title);
        if (task.Tags.Count > 0)
        {
            sb.Append(' ');
            sb.Append(string.Join(' ', task.Tags));
        }

        if (!string.IsNullOrWhiteSpace(task.Notes))
        {
            sb.Append(' ');
            sb.Append(task.Notes.Length > 1000 ? task.Notes[..1000] : task.Notes);
        }

        if (task.SubTasks.Count > 0)
        {
            sb.Append(' ');
            sb.Append(string.Join(' ', task.SubTasks.Select(s => s.Title)));
        }

        return sb.ToString();
    }

    private static string ComputeContentHash(string text)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
