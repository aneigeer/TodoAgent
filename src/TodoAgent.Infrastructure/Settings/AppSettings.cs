using TodoAgent.Domain.Speech;

namespace TodoAgent.Infrastructure.Settings;

public enum AppThemePreference
{
    System = 0,
    Light = 1,
    Dark = 2,
}

public enum ApiKeySource
{
    None = 0,
    Environment = 1,
    SavedSettings = 2,
}

public enum SpeechEngineMode
{
    Auto = 0,
    LocalWhisper = 1,
    OpenAiCompatibleApi = 2,
    Demo = 3,
}

public sealed record WindowSettings
{
    public double Width { get; init; } = 1240;

    public double Height { get; init; } = 780;

    public int? PositionX { get; init; }

    public int? PositionY { get; init; }

    public bool IsMaximized { get; init; }
}

public sealed record LlmProviderSettings
{
    public bool UseDemoMode { get; init; } = true;

    public string ProviderName { get; init; } = "OpenAI Compatible";

    public string BaseUrl { get; init; } = "https://api.openai.com/v1";

    public string Model { get; init; } = "gpt-4o-mini";

    public string ApiKey { get; init; } = string.Empty;

    public string EmbeddingBaseUrl { get; init; } = string.Empty;

    public string EmbeddingModel { get; init; } = string.Empty;

    public int TimeoutSeconds { get; init; } = 45;
}

public sealed record SpeechSettings
{
    public SpeechEngineMode EngineMode { get; init; } = SpeechEngineMode.Auto;

    public AudioCaptureSource CaptureSource { get; init; } = AudioCaptureSource.SystemAndMicrophone;

    public string WhisperModel { get; init; } = "base";

    public string LanguageHint { get; init; } = "auto";

    public string ApiTranscriptionModel { get; init; } = "whisper-1";
}

public enum WorkspaceTeamRole
{
    None = 0,
    Leader = 1,
    Member = 2,
}

public sealed record TeamSettings
{
    public bool IsEnterpriseModeEnabled { get; init; }

    public WorkspaceTeamRole WorkspaceRole { get; init; } = WorkspaceTeamRole.None;

    public Guid? ActiveMemberId { get; init; }

    public string LeaderPasscodeHash { get; init; } = string.Empty;

    public int SyncPort { get; init; } = 19527;

    public string HostPairingCode { get; init; } = string.Empty;

    public string RemoteHostUrl { get; init; } = "https://127.0.0.1:19527";

    public string RemotePairingCode { get; init; } = string.Empty;

    public string RemoteSessionToken { get; init; } = string.Empty;

    public string ClientDeviceSecret { get; init; } = string.Empty;

    public string RemoteCertificateFingerprint { get; init; } = string.Empty;
}

public sealed record AppSettings
{
    public AppThemePreference Theme { get; init; } = AppThemePreference.System;

    public WindowSettings Window { get; init; } = new();

    public LlmProviderSettings Llm { get; init; } = new();

    public SpeechSettings Speech { get; init; } = new();

    public TeamSettings Team { get; init; } = new();
}
