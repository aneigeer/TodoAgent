using System.Numerics;
using System.Runtime.InteropServices;
using TodoAgent.Domain.Models;
using TodoAgent.Domain.Search;

namespace TodoAgent.Infrastructure.Search;

/// <summary>
/// Pure vector serialization, SIMD similarity scoring, and RRF reranking utilities for hybrid search.
/// </summary>
internal static class HybridSearchMath
{
    public const double RrfK = 60.0;
    private const double LexicalWeight = 1.05;
    private const double VectorWeight = 1.0;

    public static byte[] SerializeFloatArray(float[] vector)
    {
        var bytes = new byte[vector.Length * sizeof(float)];
        MemoryMarshal.AsBytes(vector.AsSpan()).CopyTo(bytes);
        return bytes;
    }

    public static float[] DeserializeFloatArray(byte[] bytes)
    {
        if (bytes.Length == 0 || bytes.Length % sizeof(float) != 0)
        {
            return [];
        }

        var vector = new float[bytes.Length / sizeof(float)];
        MemoryMarshal.Cast<byte, float>(bytes).CopyTo(vector);
        return vector;
    }

    public static float[] NormalizeVector(float[] vector)
    {
        double squaredNorm = 0;
        foreach (double value in vector)
        {
            squaredNorm += value * value;
        }

        if (!double.IsFinite(squaredNorm) || squaredNorm <= 0)
        {
            return [];
        }

        var scale = 1 / Math.Sqrt(squaredNorm);
        if (Math.Abs(scale - 1) < 1e-7)
        {
            return vector;
        }

        var normalized = new float[vector.Length];
        for (var i = 0; i < vector.Length; i++)
        {
            normalized[i] = (float)(vector[i] * scale);
        }

        return normalized;
    }

    public static double DotProduct(ReadOnlySpan<float> left, ReadOnlySpan<float> right)
    {
        if (left.Length == 0 || left.Length != right.Length)
        {
            return 0;
        }

        var accumulator = Vector<float>.Zero;
        var width = Vector<float>.Count;
        var offset = 0;
        for (; offset <= left.Length - width; offset += width)
        {
            accumulator += new Vector<float>(left.Slice(offset, width)) * new Vector<float>(right.Slice(offset, width));
        }

        double dot = Vector.Sum(accumulator);
        for (; offset < left.Length; offset++)
        {
            dot += left[offset] * right[offset];
        }

        return Math.Clamp(dot, -1, 1);
    }

    public static List<HybridSearchHit> FuseAndRerank(
        Dictionary<Guid, TodoItem> tasksById,
        Dictionary<Guid, int> lexicalRank,
        Dictionary<Guid, (int Rank, double Similarity)> vectorRank,
        string normalizedQuery,
        bool includeArchived,
        int limit)
    {
        var fused = new List<HybridSearchHit>(tasksById.Count);
        foreach (var (id, task) in tasksById)
        {
            if (!includeArchived && task.Status == TodoStatus.Archived)
            {
                continue;
            }

            var hasLex = lexicalRank.TryGetValue(id, out var lRank);
            var hasVec = vectorRank.TryGetValue(id, out var vInfo);

            var rrfScore = (hasLex ? LexicalWeight / (RrfK + lRank) : 0.0)
                + (hasVec ? VectorWeight / (RrfK + vInfo.Rank) : 0.0);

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
        return fused.Take(limit).ToList();
    }
}
