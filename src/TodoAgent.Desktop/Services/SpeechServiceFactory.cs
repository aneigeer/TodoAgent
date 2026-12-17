using Serilog;
using TodoAgent.Agent.Speech;
using TodoAgent.Domain.Speech;
using TodoAgent.Infrastructure.Audio;
using TodoAgent.Infrastructure.Settings;

namespace TodoAgent.Desktop.Services;

public interface ISpeechServiceFactory
{
    WhisperModelManager ModelManager { get; }

    ISpeechToTextService Create(AppSettings settings);

    string FormatEngineBadge(AppSettings settings);
}

public sealed class SpeechServiceFactory : ISpeechServiceFactory, IDisposable
{
    private readonly AppSettingsStore _settingsStore;
    private readonly ILogger? _logger;
    private readonly HttpClient _httpClient = new(
        new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(2) },
        disposeHandler: true);

    public SpeechServiceFactory(
        AppSettingsStore settingsStore,
        WhisperModelManager modelManager,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(settingsStore);
        ArgumentNullException.ThrowIfNull(modelManager);

        _settingsStore = settingsStore;
        ModelManager = modelManager;
        _logger = logger;
    }

    public WhisperModelManager ModelManager { get; }

    public ISpeechToTextService Create(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        return ResolveMode(settings) switch
        {
            SpeechEngineMode.LocalWhisper => new WhisperLocalSpeechToTextService(
                ModelManager,
                settings.Speech.WhisperModel,
                _logger),
            SpeechEngineMode.OpenAiCompatibleApi => CreateApiService(settings),
            _ => new DemoSpeechToTextService(),
        };
    }

    public string FormatEngineBadge(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        return ResolveMode(settings) switch
        {
            SpeechEngineMode.LocalWhisper => $"本地 Whisper ({settings.Speech.WhisperModel})",
            SpeechEngineMode.OpenAiCompatibleApi => $"API 转写 ({settings.Speech.ApiTranscriptionModel})",
            _ => "未配置转写",
        };
    }

    public void Dispose()
    {
        _httpClient.Dispose();
        ModelManager.Dispose();
    }

    private SpeechEngineMode ResolveMode(AppSettings settings)
    {
        if (settings.Speech.EngineMode != SpeechEngineMode.Auto)
        {
            return settings.Speech.EngineMode;
        }

        if (ModelManager.IsModelDownloaded(settings.Speech.WhisperModel))
        {
            return SpeechEngineMode.LocalWhisper;
        }

        var (apiKey, _) = _settingsStore.ResolveApiKey(settings);
        if (!settings.Llm.UseDemoMode && !string.IsNullOrWhiteSpace(apiKey))
        {
            return SpeechEngineMode.OpenAiCompatibleApi;
        }

        return SpeechEngineMode.Demo;
    }

    private OpenAiCompatibleSpeechToTextService CreateApiService(AppSettings settings)
    {
        var (apiKey, _) = _settingsStore.ResolveApiKey(settings);
        var options = new OpenAiSpeechOptions(
            BaseUrl: settings.Llm.BaseUrl,
            Model: settings.Speech.ApiTranscriptionModel,
            ApiKey: apiKey,
            TimeoutSeconds: Math.Max(90, settings.Llm.TimeoutSeconds));
        return new OpenAiCompatibleSpeechToTextService(_httpClient, options);
    }
}
