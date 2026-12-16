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

    public int TimeoutSeconds { get; init; } = 45;
}

public sealed record AppSettings
{
    public AppThemePreference Theme { get; init; } = AppThemePreference.System;

    public WindowSettings Window { get; init; } = new();

    public LlmProviderSettings Llm { get; init; } = new();
}
