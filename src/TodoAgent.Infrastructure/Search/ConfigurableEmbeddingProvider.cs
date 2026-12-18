using TodoAgent.Domain.Search;
using TodoAgent.Infrastructure.Settings;

namespace TodoAgent.Infrastructure.Search;

/// <summary>
/// Dynamically resolves either <see cref="OpenAiCompatibleEmbeddingProvider"/> (when configured via
/// environment variables or <see cref="AppSettings.Llm"/>) or falls back to <see cref="LocalHashEmbeddingProvider"/>.
/// </summary>
public sealed class ConfigurableEmbeddingProvider : IEmbeddingProvider, IDisposable
{
    private readonly Func<AppSettings?> _settingsAccessor;
    private readonly LocalHashEmbeddingProvider _fallback = new();
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;

    public ConfigurableEmbeddingProvider(
        Func<AppSettings?>? settingsAccessor = null,
        HttpClient? httpClient = null)
    {
        _settingsAccessor = settingsAccessor ?? (() => null);
        if (httpClient is not null)
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }
        else
        {
            _httpClient = new HttpClient(new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            });
            _ownsHttpClient = true;
        }
    }

    public string ModelName => ResolveActiveProvider().ModelName;

    public int Dimensions => ResolveActiveProvider().Dimensions;

    public bool IsLocalFast => ResolveActiveProvider().IsLocalFast;

    public Task<float[]> EmbedAsync(string text, CancellationToken cancellationToken = default) =>
        ResolveActiveProvider().EmbedAsync(text, cancellationToken);

    public Task<IReadOnlyList<float[]>> EmbedBatchAsync(
        IReadOnlyList<string> texts,
        CancellationToken cancellationToken = default) =>
        ResolveActiveProvider().EmbedBatchAsync(texts, cancellationToken);

    internal IEmbeddingProvider ResolveActiveProvider()
    {
        var envModel = Environment.GetEnvironmentVariable("TODOAGENT_EMBEDDING_MODEL")?.Trim();
        var envBaseUrl = Environment.GetEnvironmentVariable("TODOAGENT_EMBEDDING_BASE_URL")?.Trim();
        var envApiKey = Environment.GetEnvironmentVariable("TODOAGENT_EMBEDDING_API_KEY")?.Trim();

        var settings = _settingsAccessor();
        var llm = settings?.Llm;

        var model = !string.IsNullOrWhiteSpace(envModel)
            ? envModel
            : llm?.EmbeddingModel?.Trim();

        if (string.IsNullOrWhiteSpace(model))
        {
            return _fallback;
        }

        var baseUrl = !string.IsNullOrWhiteSpace(envBaseUrl)
            ? envBaseUrl
            : !string.IsNullOrWhiteSpace(llm?.EmbeddingBaseUrl)
                ? llm.EmbeddingBaseUrl.Trim()
                : llm?.BaseUrl?.Trim() ?? "https://api.openai.com/v1";

        var apiKey = !string.IsNullOrWhiteSpace(envApiKey)
            ? envApiKey
            : llm is not null
                ? AppSettingsStore.ResolveEffectiveApiKey(llm).ApiKey
                : Environment.GetEnvironmentVariable("TODOAGENT_API_KEY")?.Trim()
                  ?? Environment.GetEnvironmentVariable("OPENAI_API_KEY")?.Trim()
                  ?? string.Empty;

        var isLocalhost = baseUrl.Contains("localhost", StringComparison.OrdinalIgnoreCase)
            || baseUrl.Contains("127.0.0.1", StringComparison.OrdinalIgnoreCase);

        if (string.IsNullOrWhiteSpace(apiKey) && !isLocalhost)
        {
            return _fallback;
        }

        return new OpenAiCompatibleEmbeddingProvider(
            _httpClient,
            baseUrl: baseUrl,
            modelName: model,
            apiKey: apiKey);
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }
}
