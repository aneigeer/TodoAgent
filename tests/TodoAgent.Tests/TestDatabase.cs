using TodoAgent.Infrastructure.Persistence;

namespace TodoAgent.Tests;

internal sealed class TestDatabase : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"todoagent-{Guid.NewGuid():N}.db");

    public SqliteTodoRepository Open() => SqliteTodoRepository.FromDatabasePath(_path);

    public void Dispose()
    {
        foreach (var suffix in new[] { string.Empty, "-wal", "-shm" })
        {
            try { File.Delete(_path + suffix); }
            catch (IOException) { /* A pooled SQLite connection can still hold the file on Windows. */ }
        }
    }
}
