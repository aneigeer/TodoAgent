using TodoAgent.Agent.Tools;
using TodoAgent.Agent.Validation;
using TodoAgent.Infrastructure.Persistence;
using TodoAgent.Infrastructure.Search;

namespace TodoAgent.McpServer;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        var dbPath = ResolveDatabasePath(args);
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        using var repository = SqliteTodoRepository.FromDatabasePath(dbPath);
        await repository.InitializeAsync(cts.Token).ConfigureAwait(false);

        var hybridSearch = new SqliteHybridSearchService(repository, new LocalHashEmbeddingProvider(), TimeProvider.System);
        var readTools = new TodoReadTools(repository, TimeProvider.System, hybridSearch);
        var validator = new ActionPlanValidator(repository, timeProvider: TimeProvider.System);
        var server = new McpStdioServer(readTools, validator);

        await server.RunAsync(Console.In, Console.Out, cts.Token).ConfigureAwait(false);
        return 0;
    }

    private static string ResolveDatabasePath(string[] args)
    {
        foreach (var arg in args)
        {
            if (arg.StartsWith("--db=", StringComparison.OrdinalIgnoreCase))
            {
                var path = arg["--db=".Length..].Trim();
                if (!string.IsNullOrWhiteSpace(path))
                {
                    return path;
                }
            }
        }

        var envPath = Environment.GetEnvironmentVariable("TODOAGENT_DB_PATH");
        if (!string.IsNullOrWhiteSpace(envPath))
        {
            return envPath.Trim();
        }

        var dataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "TodoAgent");
        return Path.Combine(dataDir, "todoagent.db");
    }
}
