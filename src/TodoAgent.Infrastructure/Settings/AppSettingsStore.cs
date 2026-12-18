using System.Globalization;
using System.Text.Json;
using Serilog;

namespace TodoAgent.Infrastructure.Settings;

/// <summary>
/// Persists local desktop settings atomically under LocalApplicationData with:
/// - Environment-variable API key precedence
/// - At-rest encryption for all 5 local credentials (DPAPI on Windows, AES-256-GCM on Linux/macOS)
/// - Rolling .bak backup and corruption quarantine (never silently wiping broken config)
/// </summary>
public sealed class AppSettingsStore : IDisposable
{
    public const string PrimaryApiKeyEnvVar = "TODOAGENT_API_KEY";
    public const string FallbackApiKeyEnvVar = "OPENAI_API_KEY";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    private readonly string _settingsPath;
    private readonly string _backupPath;
    private readonly Func<string, string?> _environmentReader;
    private readonly LocalSecretProtector _secretProtector;
    private readonly ILogger? _logger;
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private bool _disposed;

    public AppSettings CurrentSnapshot { get; private set; } = new();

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
        _backupPath = $"{settingsPath}.bak";
        _environmentReader = environmentReader ?? Environment.GetEnvironmentVariable;
        var dir = Path.GetDirectoryName(Path.GetFullPath(settingsPath)) ?? Path.GetTempPath();
        _secretProtector = new LocalSecretProtector(dir, logger);
        _logger = logger;
    }

    public async Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!File.Exists(_settingsPath))
        {
            if (File.Exists(_backupPath))
            {
                var recovered = await TryLoadFileAsync(_backupPath, cancellationToken).ConfigureAwait(false);
                if (recovered is not null)
                {
                    _logger?.Warning("Recovered settings from backup file {BackupPath}", _backupPath);
                    CurrentSnapshot = recovered;
                    return recovered;
                }
            }

            CurrentSnapshot = new AppSettings();
            return CurrentSnapshot;
        }

        var primary = await TryLoadFileAsync(_settingsPath, cancellationToken).ConfigureAwait(false);
        if (primary is not null)
        {
            CurrentSnapshot = primary;
            return primary;
        }

        // Preserve the corrupted settings file instead of letting a subsequent SaveAsync overwrite it.
        QuarantineCorruptFile(_settingsPath);

        if (File.Exists(_backupPath))
        {
            var recovered = await TryLoadFileAsync(_backupPath, cancellationToken).ConfigureAwait(false);
            if (recovered is not null)
            {
                _logger?.Warning("Settings file {Path} was corrupted; restored from backup {Backup}.", _settingsPath, _backupPath);
                CurrentSnapshot = recovered;
                return recovered;
            }
        }

        CurrentSnapshot = new AppSettings();
        return CurrentSnapshot;
    }

    public async Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(settings);

        await _saveGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var sanitized = Sanitize(settings);
            var protectedForDisk = ProtectSecrets(sanitized);

            var directory = Path.GetDirectoryName(_settingsPath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            if (File.Exists(_settingsPath))
            {
                try
                {
                    File.Copy(_settingsPath, _backupPath, overwrite: true);
                }
                catch (IOException ex)
                {
                    _logger?.Debug(ex, "Unable to refresh settings backup {BackupPath}", _backupPath);
                }
            }

            var tempPath = $"{_settingsPath}.{Guid.NewGuid():N}.tmp";
            var json = JsonSerializer.Serialize(protectedForDisk, JsonOptions);
            await File.WriteAllTextAsync(tempPath, json, cancellationToken).ConfigureAwait(false);
            File.Move(tempPath, _settingsPath, overwrite: true);
            CurrentSnapshot = sanitized;
        }
        finally
        {
            _saveGate.Release();
        }
    }

    public (string ApiKey, ApiKeySource Source) ResolveApiKey(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return ResolveEffectiveApiKey(settings.Llm, _environmentReader);
    }

    public static (string ApiKey, ApiKeySource Source) ResolveEffectiveApiKey(
        LlmProviderSettings llm,
        Func<string, string?>? environmentReader = null)
    {
        ArgumentNullException.ThrowIfNull(llm);
        var readEnv = environmentReader ?? Environment.GetEnvironmentVariable;

        var primary = readEnv(PrimaryApiKeyEnvVar);
        if (!string.IsNullOrWhiteSpace(primary))
        {
            return (primary.Trim(), ApiKeySource.Environment);
        }

        var fallback = readEnv(FallbackApiKeyEnvVar);
        if (!string.IsNullOrWhiteSpace(fallback))
        {
            return (fallback.Trim(), ApiKeySource.Environment);
        }

        if (!string.IsNullOrWhiteSpace(llm.ApiKey))
        {
            return (llm.ApiKey.Trim(), ApiKeySource.SavedSettings);
        }

        return (string.Empty, ApiKeySource.None);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _saveGate.Dispose();
    }

    private async Task<AppSettings?> TryLoadFileAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            var json = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
            var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
            if (loaded is null)
            {
                return null;
            }

            return Sanitize(UnprotectSecrets(loaded));
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            _logger?.Warning(ex, "Failed to load settings from {Path}.", path);
            return null;
        }
    }

    private void QuarantineCorruptFile(string path)
    {
        try
        {
            var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
            var corruptPath = $"{path}.corrupt.{stamp}.bak";
            File.Copy(path, corruptPath, overwrite: true);
            _logger?.Warning("Quarantined corrupted settings file to {CorruptPath}", corruptPath);
        }
        catch (IOException ex)
        {
            _logger?.Debug(ex, "Failed to quarantine corrupted settings file {Path}", path);
        }
    }

    private AppSettings ProtectSecrets(AppSettings settings) => settings with
    {
        Llm = settings.Llm with
        {
            ApiKey = _secretProtector.Protect(settings.Llm.ApiKey),
        },
        Team = settings.Team with
        {
            HostPairingCode = _secretProtector.Protect(settings.Team.HostPairingCode),
            RemotePairingCode = _secretProtector.Protect(settings.Team.RemotePairingCode),
            RemoteSessionToken = _secretProtector.Protect(settings.Team.RemoteSessionToken),
            ClientDeviceSecret = _secretProtector.Protect(settings.Team.ClientDeviceSecret),
        },
    };

    private AppSettings UnprotectSecrets(AppSettings settings)
    {
        var llm = settings.Llm ?? new LlmProviderSettings();
        var team = settings.Team ?? new TeamSettings();
        return settings with
        {
            Llm = llm with
            {
                ApiKey = _secretProtector.Unprotect(llm.ApiKey),
            },
            Team = team with
            {
                HostPairingCode = _secretProtector.Unprotect(team.HostPairingCode),
                RemotePairingCode = _secretProtector.Unprotect(team.RemotePairingCode),
                RemoteSessionToken = _secretProtector.Unprotect(team.RemoteSessionToken),
                ClientDeviceSecret = _secretProtector.Unprotect(team.ClientDeviceSecret),
            },
        };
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
                    ? "https://127.0.0.1:19527"
                    : team.RemoteHostUrl.Trim().TrimEnd('/'),
            },
        };
    }
}
