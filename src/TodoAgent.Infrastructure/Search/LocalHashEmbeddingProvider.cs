using System.Globalization;
using System.Text;
using TodoAgent.Domain.Search;

namespace TodoAgent.Infrastructure.Search;

/// <summary>
/// Zero-dependency offline lexical-vector fallback using signed FNV-1a feature hashing
/// over Unicode character bigrams/trigrams and word tokens (256-dim L2-normalized vectors).
/// This is NOT a neural semantic model; configure <see cref="OpenAiCompatibleEmbeddingProvider"/>
/// when true cross-lingual / semantic embeddings are required.
/// </summary>
public sealed class LocalHashEmbeddingProvider : IEmbeddingProvider
{
    public const int DefaultDimensions = 256;

    public string ModelName => "local-ngram-hash-256";

    public int Dimensions => DefaultDimensions;

    public Task<float[]> EmbedAsync(string text, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(ComputeEmbedding(text));
    }

    public Task<IReadOnlyList<float[]>> EmbedBatchAsync(
        IReadOnlyList<string> texts,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(texts);
        cancellationToken.ThrowIfCancellationRequested();
        var results = new float[texts.Count][];
        for (var i = 0; i < texts.Count; i++)
        {
            results[i] = ComputeEmbedding(texts[i]);
        }

        return Task.FromResult<IReadOnlyList<float[]>>(results);
    }

    public static float[] ComputeEmbedding(string? text)
    {
        var vector = new float[DefaultDimensions];
        if (string.IsNullOrWhiteSpace(text))
        {
            return vector;
        }

        var normalized = NormalizeText(text);
        if (normalized.Length == 0)
        {
            return vector;
        }

        // 1. Word-level tokens (weight 2.0)
        var words = normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var word in words)
        {
            AccumulateFeature(vector, "w:" + word, 2.0f);

            // 2. Character bigrams & trigrams (handles CJK & morphological variants seamlessly)
            var runes = word.EnumerateRunes().Select(r => r.Value).ToArray();
            if (runes.Length == 1)
            {
                AccumulateFeature(vector, "c1:" + runes[0].ToString(CultureInfo.InvariantCulture), 1.5f);
                continue;
            }

            for (var i = 0; i < runes.Length - 1; i++)
            {
                AccumulateFeature(vector, $"c2:{runes[i]}:{runes[i + 1]}", 1.2f);
            }

            for (var i = 0; i < runes.Length - 2; i++)
            {
                AccumulateFeature(vector, $"c3:{runes[i]}:{runes[i + 1]}:{runes[i + 2]}", 1.0f);
            }
        }

        NormalizeL2(vector);
        return vector;
    }

    public static double CosineSimilarity(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        if (a.Length == 0 || a.Length != b.Length)
        {
            return 0.0;
        }

        double dot = 0, aSquared = 0, bSquared = 0;
        for (var i = 0; i < a.Length; i++)
        {
            double left = a[i], right = b[i];
            dot += left * right;
            aSquared += left * left;
            bSquared += right * right;
        }

        var norm = Math.Sqrt(aSquared * bSquared);
        return norm > 0 && double.IsFinite(norm) ? Math.Clamp(dot / norm, -1.0, 1.0) : 0.0;
    }

    private static string NormalizeText(string text)
    {
        var sb = new StringBuilder(text.Length);
        var lastWasSpace = true;
        foreach (var ch in text.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(ch);
                lastWasSpace = false;
            }
            else if (!lastWasSpace)
            {
                sb.Append(' ');
                lastWasSpace = true;
            }
        }

        return sb.ToString().Trim();
    }

    private static void AccumulateFeature(float[] vector, string feature, float weight)
    {
        var hash = Fnv1a64(feature);
        var index = (int)(hash % (ulong)vector.Length);
        var sign = ((hash >> 32) & 1UL) == 0 ? 1.0f : -1.0f;
        vector[index] += sign * weight;
    }

    private static ulong Fnv1a64(string text)
    {
        const ulong offsetBasis = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;
        var hash = offsetBasis;
        foreach (var ch in text)
        {
            hash ^= ch;
            hash *= prime;
        }

        return hash;
    }

    private static void NormalizeL2(float[] vector)
    {
        double sumSq = 0;
        for (var i = 0; i < vector.Length; i++)
        {
            sumSq += vector[i] * vector[i];
        }

        if (sumSq <= 1e-12)
        {
            return;
        }

        var invNorm = (float)(1.0 / Math.Sqrt(sumSq));
        for (var i = 0; i < vector.Length; i++)
        {
            vector[i] *= invNorm;
        }
    }
}
