using System.Net;
using System.Net.Http.Headers;
using System.Text;
using TodoAgent.Agent.Llm;
using TodoAgent.Agent.Orchestration;
using TodoAgent.Agent.Tools;
using TodoAgent.Agent.Validation;
using TodoAgent.Domain.Models;
using TodoAgent.Domain.Search;
using TodoAgent.Infrastructure.Persistence;
using TodoAgent.Infrastructure.Search;
using TodoAgent.McpServer;

namespace TodoAgent.Tests.Infrastructure;

public sealed class ProductionRegressionTests
{
    [Fact]
    public async Task EmbeddingFinalTimeoutFallsBackToBm25_AndCallerCancellationStillPropagates()
    {
        using var repo = new SqliteTodoRepository("Data Source=:memory:");
        await repo.InitializeAsync();
        var task = TodoItem.Create("打印房租转账凭证", DateTimeOffset.UtcNow);
        await repo.AddAsync(task);
        var requests = 0;
        using var http = new HttpClient(new Handler(async (_, token) =>
        {
            if (Interlocked.Increment(ref requests) == 1)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"data":[{"index":0,"embedding":[1,0]}]}"""),
                };
            }

            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException("Expected cancellation.");
        }));
        var provider = new OpenAiCompatibleEmbeddingProvider(http, "https://embedding.invalid", dimensions: 2,
            requestTimeout: TimeSpan.FromMilliseconds(40));
        await using var search = new SqliteHybridSearchService(repo, provider);
        await search.WarmIndexAsync();
        var result = Assert.Single(await search.SearchHybridAsync("房租"));
        Assert.Equal(task.Id, result.Task.Id);
        Assert.Null(result.VectorScore);
        Assert.Equal(4, requests);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => search.SearchHybridAsync("房租", cancellationToken: cancelled.Token));
    }

    [Fact]
    public async Task IncrementalIndexUpdatesOnlyChangedDocumentsAndRemovesDeletedTasks()
    {
        using var repo = new SqliteTodoRepository("Data Source=:memory:");
        await repo.InitializeAsync();
        var now = DateTimeOffset.UtcNow;
        var old = TodoItem.Create("租房合同", now);
        var unchanged = TodoItem.Create("出差发票报销", now);
        await repo.AddAsync(old);
        await repo.AddAsync(unchanged);
        var provider = new CountingLocalProvider();
        await using var search = new SqliteHybridSearchService(repo, provider);
        Assert.Equal(2, await search.WarmIndexAsync());
        Assert.Equal(0, await search.WarmIndexAsync());
        old.UpdateDetails(now.AddMinutes(1), title: "自来水缴费");
        await repo.UpdateAsync(old);
        await repo.DeleteAsync(unchanged.Id);
        Assert.Equal(1, await search.WarmIndexAsync());
        Assert.Equal(3, provider.IndexedDocuments);
        Assert.DoesNotContain(await search.SearchAsync("出差发票报销", HybridSearchMode.VectorOnly),
            hit => hit.Task.Id == unchanged.Id);
        Assert.Contains(await search.SearchAsync("自来水缴费", HybridSearchMode.VectorOnly),
            hit => hit.Task.Id == old.Id);
    }

    [Fact]
    public async Task IncompleteStreamCannotReturnAPlanOrRetryAlreadyDisplayedText()
    {
        var requests = 0;
        using var http = new HttpClient(new Handler((_, _) =>
        {
            requests++;
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            response.Content = new StringContent(
                "data: {\"choices\":[{\"delta\":{\"content\":\"partial\"}}]}\n\n",
                Encoding.UTF8, new MediaTypeHeaderValue("text/event-stream"));
            return Task.FromResult(response);
        }));
        var client = new OpenAiCompatibleLlmClient(http, new LlmClientOptions("https://chat.invalid", "test", ""),
            delayAsync: (_, _) => Task.CompletedTask);
        await Assert.ThrowsAsync<IOException>(() => client.CompleteAsync(
            new LlmCompletionRequest([new LlmMessage(LlmRole.User, "安排待办")], [],
                OnStreamChunk: new Progress<string>(_ => { }))));
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task ApplyRechecksDuplicateAndValidatorRejectsConflictingUpdates()
    {
        using var repo = new SqliteTodoRepository("Data Source=:memory:");
        await repo.InitializeAsync();
        var validator = new ActionPlanValidator(repo);
        var now = DateTimeOffset.UtcNow;
        var initial = await validator.ValidateAsync("""{"summary":"记事","actions":[{"type":"Create","title":"Échéance 房租"}]}""");
        var existing = TodoItem.Create("échéance 房租", now.AddDays(-2));
        await repo.AddAsync(existing);
        for (var i = 0; i < 205; i++)
        {
            await repo.AddAsync(TodoItem.Create($"另一条待办 {i}", now, priority: TodoPriority.Urgent));
        }

        Assert.False((await validator.ValidateAsync("""{"summary":"记事","actions":[{"type":"Create","title":"Échéance 房租"}]}""")).IsValid);
        var duplicate = await Assert.ThrowsAsync<TodoAgent.Domain.Validation.DomainException>(() =>
            repo.ApplyPlanAsync(initial.Plan!, null, now));
        Assert.Equal("DUPLICATE_TASK_TITLE", duplicate.Code);

        var conflict = await validator.ValidateAsync($$"""
            {"summary":"更新","actions":[{"type":"Update","targetTaskId":"{{existing.Id}}",
              "clearDueDate":true,"dueDate":"2026-12-31"}]}
            """);
        Assert.False(conflict.IsValid);
        Assert.Contains(conflict.Errors, error => error.Contains("mutually exclusive", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FirstTurnBudgetRejectsBeforeIssuingHttpRequest()
    {
        using var repo = new SqliteTodoRepository("Data Source=:memory:");
        await repo.InitializeAsync();
        var sent = false;
        using var http = new HttpClient(new Handler((_, _) =>
        {
            sent = true;
            throw new InvalidOperationException("Unexpected API call.");
        }));
        var client = new OpenAiCompatibleLlmClient(http, new LlmClientOptions("https://chat.invalid", "test", ""));
        var planner = new TaskPlanningAgent(client, new TodoReadTools(repo), new ActionPlanValidator(repo),
            options: new TaskPlanningAgentOptions(MaxTotalTokens: 512, MaxContextChars: 48_000));
        var result = await planner.PlanAsync(new string('任', 2048));
        Assert.False(result.Succeeded);
        Assert.False(sent);
        Assert.Contains("token budget", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PersistedProposalAndTaskChangesCommitTogether()
    {
        using var repo = new SqliteTodoRepository("Data Source=:memory:");
        await repo.InitializeAsync();
        var validator = new ActionPlanValidator(repo);
        var result = await validator.ValidateAsync("""{"summary":"记事","actions":[{"type":"Create","title":"确认房屋验收"}]}""");
        var plan = Assert.IsType<TodoAgent.Domain.Agent.AgentActionPlan>(result.Plan);
        var now = DateTimeOffset.UtcNow;
        await repo.SavePendingAgentRunAsync(plan.PlanId, "{}", "{}", now);
        await repo.ApplyPlanAsync(plan, null, now);
        Assert.Null(await repo.LoadLatestPendingAgentRunAsync());
        Assert.Equal("applied", Assert.Single(await repo.ListRecentRunsAsync()).Status);
        var error = await Assert.ThrowsAsync<TodoAgent.Domain.Validation.DomainException>(() => repo.ApplyPlanAsync(plan, null, now));
        Assert.Equal("PLAN_ALREADY_RESOLVED", error.Code);
        Assert.Single(await repo.ListAllTasksAsync());
    }

    [Fact]
    public async Task RpcDoesNotReplyToValidNotificationsAndStillRepliesToRequests()
    {
        using var repo = new SqliteTodoRepository("Data Source=:memory:");
        await repo.InitializeAsync();
        using var server = new McpStdioServer(new TodoReadTools(repo), new ActionPlanValidator(repo));
        using var input = new StringReader("""
            {"jsonrpc":"2.0","method":"tools/call"}
            {"jsonrpc":"2.0","method":"ping"}
            {"jsonrpc":"2.0","id":7,"method":"ping"}
            """);
        using var output = new StringWriter();
        await server.RunAsync(input, output);
        Assert.Contains("\"id\":7", Assert.Single(output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)));
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }

    private sealed class CountingLocalProvider : IEmbeddingProvider
    {
        private readonly LocalHashEmbeddingProvider _inner = new();
        public int IndexedDocuments { get; private set; }
        public string ModelName => "counting-hash";
        public int Dimensions => _inner.Dimensions;
        public bool IsLocalFast => true;

        public Task<float[]> EmbedAsync(string text, CancellationToken cancellationToken = default) =>
            _inner.EmbedAsync(text, cancellationToken);

        public Task<IReadOnlyList<float[]>> EmbedBatchAsync(IReadOnlyList<string> texts, CancellationToken cancellationToken = default)
        {
            IndexedDocuments += texts.Count;
            return _inner.EmbedBatchAsync(texts, cancellationToken);
        }
    }
}
