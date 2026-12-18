using TodoAgent.Agent.Observability;
using TodoAgent.Agent.Tools;
using TodoAgent.Agent.Validation;
using TodoAgent.Infrastructure.Persistence;
using TodoAgent.Infrastructure.Search;

namespace TodoAgent.McpServer;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        var evalSearchPath = GetOptionValue(args, "--eval-search");
        if (!string.IsNullOrWhiteSpace(evalSearchPath))
        {
            return await EvalRunner.RunSearchEvalAsync(evalSearchPath, cts.Token).ConfigureAwait(false);
        }

        var evalAgentPath = GetOptionValue(args, "--eval-agent");
        if (!string.IsNullOrWhiteSpace(evalAgentPath))
        {
            var liveMode = args.Any(a => string.Equals(a, "--live", StringComparison.OrdinalIgnoreCase));
            var baseUrl = GetOptionValue(args, "--base-url");
            var model = GetOptionValue(args, "--model");
            return await EvalRunner.RunAgentEvalAsync(evalAgentPath, liveMode, baseUrl, model, cts.Token)
                .ConfigureAwait(false);
        }

        var benchCountStr = GetOptionValue(args, "--benchmark-scale");
        if (!string.IsNullOrWhiteSpace(benchCountStr)
            && int.TryParse(benchCountStr, out var benchCount))
        {
            return await EvalRunner.RunScaleBenchmarkAsync(benchCount, cts.Token).ConfigureAwait(false);
        }

        var dbPath = ResolveDatabasePath(args);
        var logsDir = Path.Combine(
            Path.GetDirectoryName(Path.GetFullPath(dbPath)) ?? Path.GetTempPath(),
            "logs");

        await using var telemetry = new AgentTelemetryExporter(logsDir);
        using var embeddingProvider = new ConfigurableEmbeddingProvider();
        using var repository = SqliteTodoRepository.FromDatabasePath(dbPath);
        await repository.InitializeAsync(cts.Token).ConfigureAwait(false);

        await using var hybridSearch = new SqliteHybridSearchService(repository, embeddingProvider, TimeProvider.System);
        var readTools = new TodoReadTools(repository, TimeProvider.System, hybridSearch);
        var validator = new ActionPlanValidator(repository, timeProvider: TimeProvider.System);
        using var server = new McpStdioServer(readTools, validator, Console.Error, requireInitializeHandshake: true);

        await server.RunAsync(Console.In, Console.Out, cts.Token).ConfigureAwait(false);
        return 0;
    }

    private static string? GetOptionValue(string[] args, string optionName)
    {
        var prefix = optionName + "=";
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return arg[prefix.Length..].Trim();
            }

            if (string.Equals(arg, optionName, StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                return args[i + 1].Trim();
            }
        }

        return null;
    }

    private static string ResolveDatabasePath(string[] args)
    {
        var dbArg = GetOptionValue(args, "--db");
        if (!string.IsNullOrWhiteSpace(dbArg))
        {
            return dbArg;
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
