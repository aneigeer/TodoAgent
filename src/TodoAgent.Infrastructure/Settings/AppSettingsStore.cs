using System.Text.Json;
using Serilog;

namespace TodoAgent.Infrastructure.Settings;

/// <summary>
/// Persists local desktop settings atomically under LocalApplicationData with environment-variable API key precedence.
/// </summary>
public sealed class AppSettingsStore
{
    public const string PrimaryApiKeyEnvVar = "TODOAGENT_API_KEY";
    public const string FallbackApiKeyEnvVar = "OPENAI_API_KEY";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    private readonly string _settingsPath;
    private readonly Func<string, string?> _environmentReader;
    private readonly ILogger? _logger;
    private readonly SemaphoreSlim _saveGate = new(1, 1);

    public AppSettingsStore(
        string settingsPath,
        Func<string, string?>? environmentReader = null,
        ILogger? logger = null)
    {
        if (string.IsNullOrWhiteSpace(settingsPath))
        {
            throw new ArgumentException("Settings path cannot be empty.", nameof(settingsPath));
        }

        _settingsPath = settingsPath;
        _environmentReader = environmentReader ?? Environment.GetEnvironmentVariable;
        _logger = logger;
    }

    public async Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_settingsPath))
        {
            return new AppSettings();
        }

        try
        {
            var json = await File.ReadAllTextAsync(_settingsPath, cancellationToken).ConfigureAwait(false);
            var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
            return Sanitize(loaded ?? new AppSettings());
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            _logger?.Warning(ex, "Failed to load settings from {Path}; falling back to defaults.", _settingsPath);
            return new AppSettings();
        }
    }

    public async Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);

        await _saveGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var sanitized = Sanitize(settings);
            var directory = Path.GetDirectoryName(_settingsPath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var tempPath = $"{_settingsPath}.{Guid.NewGuid():N}.tmp";
            var json = JsonSerializer.Serialize(sanitized, JsonOptions);
            await File.WriteAllTextAsync(tempPath, json, cancellationToken).ConfigureAwait(false);
            File.Move(tempPath, _settingsPath, overwrite: true);
        }
        finally
        {
            _saveGate.Release();
        }
    }

    public (string ApiKey, ApiKeySource Source) ResolveApiKey(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var primary = _environmentReader(PrimaryApiKeyEnvVar);
        if (!string.IsNullOrWhiteSpace(primary))
        {
            return (primary.Trim(), ApiKeySource.Environment);
        }

        var fallback = _environmentReader(FallbackApiKeyEnvVar);
        if (!string.IsNullOrWhiteSpace(fallback))
        {
            return (fallback.Trim(), ApiKeySource.Environment);
        }

        if (!string.IsNullOrWhiteSpace(settings.Llm.ApiKey))
        {
            return (settings.Llm.ApiKey.Trim(), ApiKeySource.SavedSettings);
        }

        return (string.Empty, ApiKeySource.None);
    }

    private static AppSettings Sanitize(AppSettings settings)
    {
        var window = settings.Window ?? new WindowSettings();
        var llm = settings.Llm ?? new LlmProviderSettings();
        var speech = settings.Speech ?? new SpeechSettings();
        var team = settings.Team ?? new TeamSettings();

        var clampedWidth = Math.Clamp(window.Width, 920, 3840);
        var clampedHeight = Math.Clamp(window.Height, 600, 2160);
        var clampedTimeout = Math.Clamp(llm.TimeoutSeconds, 5, 180);

        var normalizedWhisperModel = speech.WhisperModel?.Trim().ToLowerInvariant() switch
        {
            "tiny" => "tiny",
            "small" => "small",
            _ => "base",
        };

        var normalizedLang = speech.LanguageHint?.Trim().ToLowerInvariant() switch
        {
            "zh" => "zh",
            "ja" => "ja",
            "en" => "en",
            _ => "auto",
        };

        return settings with
        {
            Window = window with
            {
                Width = clampedWidth,
                Height = clampedHeight,
            },
            Llm = llm with
            {
                BaseUrl = string.IsNullOrWhiteSpace(llm.BaseUrl)
                    ? "https://api.openai.com/v1"
                    : llm.BaseUrl.Trim().TrimEnd('/'),
                Model = string.IsNullOrWhiteSpace(llm.Model)
                    ? "gpt-4o-mini"
                    : llm.Model.Trim(),
                TimeoutSeconds = clampedTimeout,
            },
            Speech = speech with
            {
                WhisperModel = normalizedWhisperModel,
                LanguageHint = normalizedLang,
                ApiTranscriptionModel = string.IsNullOrWhiteSpace(speech.ApiTranscriptionModel)
                    ? "whisper-1"
                    : speech.ApiTranscriptionModel.Trim(),
            },
            Team = team with
            {
                SyncPort = Math.Clamp(team.SyncPort, 1024, 65535),
                RemoteHostUrl = string.IsNullOrWhiteSpace(team.RemoteHostUrl)
                    ? "http://127.0.0.1:19527"
                    : team.RemoteHostUrl.Trim().TrimEnd('/'),
            },
        };
    }
}
