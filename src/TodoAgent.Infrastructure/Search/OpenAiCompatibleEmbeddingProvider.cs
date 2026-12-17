using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TodoAgent.Domain.Search;

namespace TodoAgent.Infrastructure.Search;

/// <summary>
/// OpenAI-compatible /v1/embeddings provider supporting OpenAI, Qwen, DeepSeek gateways, and local Ollama.
/// </summary>
public sealed class OpenAiCompatibleEmbeddingProvider : IEmbeddingProvider
{
    private readonly HttpClient _httpClient;
    private readonly string _baseUrl;
    private readonly string _apiKey;

    public OpenAiCompatibleEmbeddingProvider(
        HttpClient httpClient,
        string baseUrl,
        string modelName = "text-embedding-3-small",
        string apiKey = "",
        int dimensions = 1536)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        _httpClient = httpClient;
        _baseUrl = string.IsNullOrWhiteSpace(baseUrl) ? "https://api.openai.com/v1" : baseUrl.Trim().TrimEnd('/');
        ModelName = string.IsNullOrWhiteSpace(modelName) ? "text-embedding-3-small" : modelName.Trim();
        _apiKey = apiKey?.Trim() ?? string.Empty;
        Dimensions = Math.Max(1, dimensions);
    }

    public string ModelName { get; }

    public int Dimensions { get; }

    public async Task<float[]> EmbedAsync(string text, CancellationToken cancellationToken = default)
    {
        var endpoint = _baseUrl.EndsWith("/embeddings", StringComparison.OrdinalIgnoreCase)
            ? _baseUrl
            : $"{_baseUrl}/embeddings";

        var payload = new JsonObject
        {
            ["model"] = ModelName,
            ["input"] = text ?? string.Empty,
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        if (!string.IsNullOrWhiteSpace(_apiKey))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
        }

        using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Embedding API returned HTTP {(int)resp.StatusCode}: {body}", null, resp.StatusCode);
        }

        using var doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("data", out var data)
            || data.ValueKind != JsonValueKind.Array
            || data.GetArrayLength() == 0
            || !data[0].TryGetProperty("embedding", out var embEl)
            || embEl.ValueKind != JsonValueKind.Array)
        {
            throw new JsonException("Embedding API response missing data[0].embedding array.");
        }

        var vector = new float[embEl.GetArrayLength()];
        var i = 0;
        foreach (var val in embEl.EnumerateArray())
        {
            vector[i++] = val.GetSingle();
        }

        // L2-normalize so cosine similarity reduces to dot product.
        double normSq = 0;
        for (var j = 0; j < vector.Length; j++) normSq += vector[j] * vector[j];
        if (normSq > 1e-12)
        {
            var inv = (float)(1.0 / Math.Sqrt(normSq));
            for (var j = 0; j < vector.Length; j++) vector[j] *= inv;
        }

        return vector;
    }
}
