using TodoAgent.Infrastructure.Logging;
using TodoAgent.Infrastructure.Settings;

namespace TodoAgent.Tests.Infrastructure;

public sealed class AppSettingsStoreTests
{
    [Fact]
    public async Task LoadSaveAndApiKeyPrecedence_ShouldWorkAsDesigned()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"todoagent-settings-{Guid.NewGuid():N}");
        var settingsPath = Path.Combine(tempDir, "settings.json");
        var logsDir = Path.Combine(tempDir, "logs");

        try
        {
            var env = new Dictionary<string, string?>();
            var store = new AppSettingsStore(settingsPath, key => env.GetValueOrDefault(key));

            var defaults = await store.LoadAsync();
            Assert.True(defaults.Llm.UseDemoMode);
            Assert.Equal(AppThemePreference.System, defaults.Theme);

            var updated = defaults with
            {
                Theme = AppThemePreference.Dark,
                Window = defaults.Window with { Width = 1400, Height = 850, PositionX = 100, PositionY = 80 },
                Llm = defaults.Llm with
                {
                    UseDemoMode = false,
                    BaseUrl = "https://api.deepseek.com/v1/",
                    Model = "deepseek-chat",
                    ApiKey = "saved-key",
                },
            };

            await store.SaveAsync(updated);
            var reloaded = await store.LoadAsync();

            Assert.Equal(AppThemePreference.Dark, reloaded.Theme);
            Assert.Equal(1400, reloaded.Window.Width);
            Assert.Equal("https://api.deepseek.com/v1", reloaded.Llm.BaseUrl);
            Assert.Equal("deepseek-chat", reloaded.Llm.Model);

            // Saved key when env is absent.
            var (key1, source1) = store.ResolveApiKey(reloaded);
            Assert.Equal("saved-key", key1);
            Assert.Equal(ApiKeySource.SavedSettings, source1);

            // OPENAI_API_KEY overrides saved settings.
            env[AppSettingsStore.FallbackApiKeyEnvVar] = "openai-env-key";
            var (key2, source2) = store.ResolveApiKey(reloaded);
            Assert.Equal("openai-env-key", key2);
            Assert.Equal(ApiKeySource.Environment, source2);

            // TODOAGENT_API_KEY takes highest priority.
            env[AppSettingsStore.PrimaryApiKeyEnvVar] = "todoagent-env-key";
            var (key3, source3) = store.ResolveApiKey(reloaded);
            Assert.Equal("todoagent-env-key", key3);
            Assert.Equal(ApiKeySource.Environment, source3);

            // Verify Serilog rolling file logger writes cleanly.
            using (var logger = AppLoggerFactory.CreateLogger(logsDir))
            {
                logger.Information("Smoke test structured log entry {Value}", 42);
            }

            Assert.NotEmpty(Directory.GetFiles(logsDir, "todoagent-*.log"));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task LoadAsync_WhenJsonCorrupted_ShouldFallbackToDefaults()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"todoagent-corrupt-{Guid.NewGuid():N}");
        var settingsPath = Path.Combine(tempDir, "settings.json");

        try
        {
            Directory.CreateDirectory(tempDir);
            await File.WriteAllTextAsync(settingsPath, "{ not valid json");

            var store = new AppSettingsStore(settingsPath);
            var settings = await store.LoadAsync();

            Assert.True(settings.Llm.UseDemoMode);
            Assert.Equal(1240, settings.Window.Width);
            Assert.NotEmpty(Directory.GetFiles(tempDir, "settings.json.corrupt.*.bak"));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task SaveAndLoad_ShouldEncryptAllFiveLocalSecretsAtRest_AndRecoverFromBackupOnCorruption()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"todoagent-sec-{Guid.NewGuid():N}");
        var settingsPath = Path.Combine(tempDir, "settings.json");

        try
        {
            using var store = new AppSettingsStore(settingsPath);
            var original = new AppSettings
            {
                Llm = new LlmProviderSettings
                {
                    UseDemoMode = false,
                    Model = "deepseek-chat",
                    ApiKey = "sk-super-secret-api-key",
                },
                Team = new TeamSettings
                {
                    HostPairingCode = "987654",
                    RemotePairingCode = "123456",
                    RemoteSessionToken = "sess-secret-token-xyz",
                    ClientDeviceSecret = "device-secret-token-abc",
                },
            };

            await store.SaveAsync(original);
            // Save a second time so settings.json.bak is populated.
            await store.SaveAsync(original);

            var rawDiskJson = await File.ReadAllTextAsync(settingsPath);
            Assert.DoesNotContain("sk-super-secret-api-key", rawDiskJson, StringComparison.Ordinal);
            Assert.DoesNotContain("987654", rawDiskJson, StringComparison.Ordinal);
            Assert.DoesNotContain("123456", rawDiskJson, StringComparison.Ordinal);
            Assert.DoesNotContain("sess-secret-token-xyz", rawDiskJson, StringComparison.Ordinal);
            Assert.DoesNotContain("device-secret-token-abc", rawDiskJson, StringComparison.Ordinal);

            var loaded = await store.LoadAsync();
            Assert.Equal("sk-super-secret-api-key", loaded.Llm.ApiKey);
            Assert.Equal("987654", loaded.Team.HostPairingCode);
            Assert.Equal("123456", loaded.Team.RemotePairingCode);
            Assert.Equal("sess-secret-token-xyz", loaded.Team.RemoteSessionToken);
            Assert.Equal("device-secret-token-abc", loaded.Team.ClientDeviceSecret);

            // Corrupt primary file -> must quarantine corrupt file AND automatically recover from .bak!
            await File.WriteAllTextAsync(settingsPath, "{{{ corrupted");
            var recovered = await store.LoadAsync();
            Assert.Equal("deepseek-chat", recovered.Llm.Model);
            Assert.Equal("sk-super-secret-api-key", recovered.Llm.ApiKey);
            Assert.NotEmpty(Directory.GetFiles(tempDir, "settings.json.corrupt.*.bak"));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
