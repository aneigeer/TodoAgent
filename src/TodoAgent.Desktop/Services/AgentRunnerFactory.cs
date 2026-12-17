using TodoAgent.Agent.Llm;
using TodoAgent.Agent.Orchestration;
using TodoAgent.Agent.Tools;
using TodoAgent.Agent.Validation;
using TodoAgent.Domain.Abstractions;
using TodoAgent.Domain.Search;
using TodoAgent.Infrastructure.Settings;

namespace TodoAgent.Desktop.Services;

public interface IAgentRunnerFactory
{
    TaskPlanningAgent Create(AppSettings settings);

    string FormatModeBadge(AppSettings settings);
}

public sealed class AgentRunnerFactory : IAgentRunnerFactory, IDisposable
{
    private readonly ITodoReadRepository _readRepository;
    private readonly AppSettingsStore _settingsStore;
    private readonly TimeProvider _timeProvider;
    private readonly IHybridSearchService? _hybridSearch;
    private readonly HttpClient _httpClient;

    public AgentRunnerFactory(
        ITodoReadRepository readRepository,
        AppSettingsStore settingsStore,
        TimeProvider? timeProvider = null,
        IHybridSearchService? hybridSearch = null)
    {
        ArgumentNullException.ThrowIfNull(readRepository);
        ArgumentNullException.ThrowIfNull(settingsStore);

        _readRepository = readRepository;
        _settingsStore = settingsStore;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _hybridSearch = hybridSearch;
        _httpClient = new HttpClient(
            new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(2) },
            disposeHandler: true);
    }

    public TaskPlanningAgent Create(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        ILlmClient llmClient;
        if (settings.Llm.UseDemoMode)
        {
            llmClient = new DemoLlmClient(_timeProvider);
        }
        else
        {
            var (apiKey, _) = _settingsStore.ResolveApiKey(settings);
            var options = new LlmClientOptions(
                BaseUrl: settings.Llm.BaseUrl,
                Model: settings.Llm.Model,
                ApiKey: apiKey,
                TimeoutSeconds: settings.Llm.TimeoutSeconds);
            llmClient = new OpenAiCompatibleLlmClient(_httpClient, options);
        }

        var readTools = new TodoReadTools(_readRepository, _timeProvider, _hybridSearch);
        var validator = new ActionPlanValidator(_readRepository, timeProvider: _timeProvider);
        return new TaskPlanningAgent(llmClient, readTools, validator, _timeProvider);
    }

    public string FormatModeBadge(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return settings.Llm.UseDemoMode
            ? "Demo 本地引擎"
            : $"API · {settings.Llm.Model}";
    }

    public void Dispose()
    {
        _httpClient.Dispose();
    }
}
