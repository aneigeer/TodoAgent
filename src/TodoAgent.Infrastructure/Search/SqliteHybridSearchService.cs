using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using TodoAgent.Domain.Models;
using TodoAgent.Domain.Search;
using TodoAgent.Domain.Validation;
using TodoAgent.Infrastructure.Persistence;

namespace TodoAgent.Infrastructure.Search;

/// <summary>
/// Local-first Hybrid Search engine combining SQLite FTS5 BM25 lexical retrieval
/// and dense embedding vector similarity via Reciprocal Rank Fusion (RRF, k=60) + domain reranking.
/// </summary>
public sealed class SqliteHybridSearchService : IHybridSearchService
{
    private const double RrfK = 60.0;
    private const double MinVectorSimilarityThreshold = 0.08;

    private readonly SqliteTodoRepository _repository;
    private readonly IEmbeddingProvider _embeddingProvider;
    private readonly TimeProvider _timeProvider;

    public SqliteHybridSearchService(
        SqliteTodoRepository repository,
        IEmbeddingProvider? embeddingProvider = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(repository);
        _repository = repository;
        _embeddingProvider = embeddingProvider ?? new LocalHashEmbeddingProvider();
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<IReadOnlyList<HybridSearchHit>> SearchHybridAsync(
        string query,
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

        // 1. Lexical branch: FTS5 BM25 (or short-token LIKE fallback).
        var lexicalHits = await _repository
            .SearchAsync(normalizedQuery, candidateDepth, includeArchived, cancellationToken)
            .ConfigureAwait(false);

        var lexicalRank = new Dictionary<Guid, int>(lexicalHits.Count);
        for (var i = 0; i < lexicalHits.Count; i++)
        {
            lexicalRank[lexicalHits[i].Id] = i + 1;
        }

        // 2. Vector branch: ensure embeddings are fresh in SQLite todo_embeddings, then score cosine similarity.
        var allTasks = await _repository.ListAllTasksAsync(cancellationToken).ConfigureAwait(false);
        var eligibleTasks = includeArchived
            ? allTasks
            : allTasks.Where(t => t.Status != TodoStatus.Archived).ToList();

        var existingEmbeddings = await _repository
            .LoadTaskEmbeddingsAsync(_embeddingProvider.ModelName, cancellationToken)
            .ConfigureAwait(false);

        var toUpsert = new List<(Guid TaskId, string ContentHash, float[] Vector)>();
        var vectorsByTaskId = new Dictionary<Guid, float[]>(eligibleTasks.Count);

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
                var vec = await _embeddingProvider.EmbedAsync(documentText, cancellationToken).ConfigureAwait(false);
                vectorsByTaskId[task.Id] = vec;
                toUpsert.Add((task.Id, contentHash, vec));
            }
        }

        if (toUpsert.Count > 0)
        {
            await _repository
                .UpsertTaskEmbeddingsAsync(_embeddingProvider.ModelName, toUpsert, _timeProvider.GetUtcNow(), cancellationToken)
                .ConfigureAwait(false);
        }

        var queryVector = await _embeddingProvider.EmbedAsync(normalizedQuery, cancellationToken).ConfigureAwait(false);
        var vectorScored = new List<(TodoItem Task, double Similarity)>(eligibleTasks.Count);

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
        var vectorRank = new Dictionary<Guid, (int Rank, double Similarity)>();
        for (var i = 0; i < Math.Min(vectorScored.Count, candidateDepth); i++)
        {
            vectorRank[vectorScored[i].Task.Id] = (i + 1, vectorScored[i].Similarity);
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
            if (hasLex) rrfScore += 1.0 / (RrfK + lRank);
            if (hasVec) rrfScore += 1.0 / (RrfK + vInfo.Rank);

            // Reranker boost: exact title/tag substring + active status priority tie-breaker.
            var rerankBoost = 0.0;
            if (task.Title.Contains(normalizedQuery, StringComparison.OrdinalIgnoreCase))
            {
                rerankBoost += 0.012;
            }

            if (task.Tags.Any(tag => tag.Equals(normalizedQuery.TrimStart('#'), StringComparison.OrdinalIgnoreCase)))
            {
                rerankBoost += 0.008;
            }

            if (task.IsActive)
            {
                rerankBoost += 0.0015 + ((int)task.Priority * 0.0003);
            }

            var reason = (hasLex, hasVec) switch
            {
                (true, true) => "hybrid(bm25+vector)",
                (true, false) => "lexical-bm25",
                _ => "vector-semantic",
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
