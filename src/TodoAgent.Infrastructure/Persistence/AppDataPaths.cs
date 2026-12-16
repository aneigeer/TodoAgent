namespace TodoAgent.Infrastructure.Persistence;

/// <summary>
/// Resolves local application data paths for SQLite storage, settings, rolling logs, models, and recordings.
/// </summary>
public sealed class AppDataPaths
{
    public AppDataPaths(string? baseDirectory = null)
    {
        BaseDirectory = string.IsNullOrWhiteSpace(baseDirectory)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "TodoAgent")
            : baseDirectory;

        DatabasePath = Path.Combine(BaseDirectory, "todoagent.db");
        SettingsPath = Path.Combine(BaseDirectory, "settings.json");
        LogsDirectory = Path.Combine(BaseDirectory, "logs");
        ModelsDirectory = Path.Combine(BaseDirectory, "models");
        RecordingsDirectory = Path.Combine(BaseDirectory, "recordings");
    }

    public string BaseDirectory { get; }

    public string DatabasePath { get; }

    public string SettingsPath { get; }

    public string LogsDirectory { get; }

    public string ModelsDirectory { get; }

    public string RecordingsDirectory { get; }

    public void EnsureDirectoriesExist()
    {
        Directory.CreateDirectory(BaseDirectory);
        Directory.CreateDirectory(LogsDirectory);
        Directory.CreateDirectory(ModelsDirectory);
        Directory.CreateDirectory(RecordingsDirectory);
    }
}
