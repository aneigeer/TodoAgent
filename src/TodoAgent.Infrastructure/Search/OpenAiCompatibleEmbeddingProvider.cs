using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TodoAgent.Domain.Search;

namespace TodoAgent.Infrastructure.Search;

/// <summary>
/// OpenAI-compatible /v1/embeddings provider supporting OpenAI, Qwen, DeepSeek gateways, and local Ollama.
/// Supports batched embedding requests, per-request timeout, and jittered transient retries.
/// </summary>
public sealed class OpenAiCompatibleEmbeddingProvider : IEmbeddingProvider
{
    public const int DefaultMaxBatchSize = 32;
    private const int MaxTransientRetries = 2;

    private readonly HttpClient _httpClient;
    private readonly string _baseUrl;
    private readonly string _apiKey;
    private readonly TimeSpan _requestTimeout;
    private readonly int _maxBatchSize;

    public OpenAiCompatibleEmbeddingProvider(
        HttpClient httpClient,
        string baseUrl,
        string modelName = "text-embedding-3-small",
        string apiKey = "",
        int dimensions = 1536,
        TimeSpan? requestTimeout = null,
        int maxBatchSize = DefaultMaxBatchSize)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        _httpClient = httpClient;
        _baseUrl = string.IsNullOrWhiteSpace(baseUrl) ? "https://api.openai.com/v1" : baseUrl.Trim().TrimEnd('/');
        ModelName = string.IsNullOrWhiteSpace(modelName) ? "text-embedding-3-small" : modelName.Trim();
        _apiKey = apiKey?.Trim() ?? string.Empty;
        Dimensions = Math.Max(1, dimensions);
        _requestTimeout = requestTimeout is { } t && t > TimeSpan.Zero ? t : TimeSpan.FromSeconds(15);
        _maxBatchSize = Math.Clamp(maxBatchSize, 1, 128);
    }

    public string ModelName { get; }

    public int Dimensions { get; }

    public bool IsLocalFast => false;

    public async Task<float[]> EmbedAsync(string text, CancellationToken cancellationToken = default)
    {
        var batch = await EmbedBatchAsync([text ?? string.Empty], cancellationToken).ConfigureAwait(false);
        return batch[0];
    }

    public async Task<IReadOnlyList<float[]>> EmbedBatchAsync(
        IReadOnlyList<string> texts,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(texts);
        if (texts.Count == 0)
        {
            return [];
        }

        var results = new float[texts.Count][];
        for (var offset = 0; offset < texts.Count; offset += _maxBatchSize)
        {
            var chunkCount = Math.Min(_maxBatchSize, texts.Count - offset);
            var chunk = new List<string>(chunkCount);
            for (var i = 0; i < chunkCount; i++)
            {
                chunk.Add(texts[offset + i] ?? string.Empty);
            }

            var chunkVectors = await SendBatchWithRetryAsync(chunk, cancellationToken).ConfigureAwait(false);
            for (var i = 0; i < chunkCount; i++)
            {
                results[offset + i] = chunkVectors[i];
            }
        }

        return results;
    }

    private async Task<float[][]> SendBatchWithRetryAsync(
        IReadOnlyList<string> chunk,
        CancellationToken cancellationToken)
    {
        var endpoint = _baseUrl.EndsWith("/embeddings", StringComparison.OrdinalIgnoreCase)
            ? _baseUrl
            : $"{_baseUrl}/embeddings";

        var inputArray = new JsonArray();
        foreach (var item in chunk)
        {
            inputArray.Add(item);
        }

        var payload = new JsonObject
        {
            ["model"] = ModelName,
            ["input"] = inputArray,
        };
        var payloadJson = payload.ToJsonString();

        for (var attempt = 0; ; attempt++)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(_requestTimeout);

            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
                {
                    Content = new StringContent(payloadJson, Encoding.UTF8, "application/json"),
                };
                if (!string.IsNullOrWhiteSpace(_apiKey))
                {
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
                }

                using var resp = await _httpClient.SendAsync(req, timeoutCts.Token).ConfigureAwait(false);
                var body = await resp.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);

                if (!resp.IsSuccessStatusCode)
                {
                    if (attempt < MaxTransientRetries && IsTransientStatusCode(resp.StatusCode))
                    {
                        await DelayWithJitterAsync(attempt, cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    throw new HttpRequestException(
                        $"Embedding API returned HTTP {(int)resp.StatusCode}: {body}",
                        null,
                        resp.StatusCode);
                }

                return ParseBatchResponse(body, chunk.Count);
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                if (attempt == MaxTransientRetries)
                {
                    throw new TimeoutException($"Embedding API timed out after {attempt + 1} attempts.", ex);
                }

                await DelayWithJitterAsync(attempt, cancellationToken).ConfigureAwait(false);
            }
            catch (HttpRequestException ex) when (attempt < MaxTransientRetries
                && (ex.StatusCode is null || IsTransientStatusCode(ex.StatusCode.Value)))
            {
                await DelayWithJitterAsync(attempt, cancellationToken).ConfigureAwait(false);
            }
            catch (IOException) when (attempt < MaxTransientRetries)
            {
                await DelayWithJitterAsync(attempt, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static float[][] ParseBatchResponse(string body, int expectedCount)
    {
        using var doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("data", out var data)
            || data.ValueKind != JsonValueKind.Array
            || data.GetArrayLength() != expectedCount)
        {
            throw new JsonException($"Embedding API response missing expected {expectedCount} data entries.");
        }

        var results = new float[expectedCount][];
        var sequentialIndex = 0;
        foreach (var item in data.EnumerateArray())
        {
            var targetIndex = item.TryGetProperty("index", out var idxEl) && idxEl.TryGetInt32(out var parsedIdx)
                ? parsedIdx
                : sequentialIndex;
            sequentialIndex++;

            if (targetIndex < 0 || targetIndex >= expectedCount)
            {
                throw new JsonException($"Embedding API response contained out-of-range index {targetIndex}.");
            }

            if (!item.TryGetProperty("embedding", out var embEl) || embEl.ValueKind != JsonValueKind.Array)
            {
                throw new JsonException("Embedding API response item missing 'embedding' array.");
            }

            var vector = new float[embEl.GetArrayLength()];
            var i = 0;
            foreach (var val in embEl.EnumerateArray())
            {
                vector[i++] = val.GetSingle();
            }

            NormalizeL2(vector);
            results[targetIndex] = vector;
        }

        for (var i = 0; i < expectedCount; i++)
        {
            if (results[i] is null)
            {
                throw new JsonException($"Embedding API response missing vector for index {i}.");
            }
        }

        return results;
    }

    private static void NormalizeL2(float[] vector)
    {
        double normSq = 0;
        for (var j = 0; j < vector.Length; j++)
        {
            normSq += vector[j] * vector[j];
        }

        if (normSq <= 1e-12)
        {
            return;
        }

        var inv = (float)(1.0 / Math.Sqrt(normSq));
        for (var j = 0; j < vector.Length; j++)
        {
            vector[j] *= inv;
        }
    }

    private static bool IsTransientStatusCode(HttpStatusCode statusCode) =>
        statusCode == HttpStatusCode.TooManyRequests || (int)statusCode >= 500;

    private static Task DelayWithJitterAsync(int attempt, CancellationToken cancellationToken)
    {
        var baseMs = (int)(300 * Math.Pow(2, attempt));
        var jitterMs = Random.Shared.Next(0, 200);
        return Task.Delay(baseMs + jitterMs, cancellationToken);
    }
}
