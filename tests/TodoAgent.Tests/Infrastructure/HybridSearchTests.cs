using System.Diagnostics;
using System.Net;
using System.Text;
using TodoAgent.Domain.Models;
using TodoAgent.Domain.Search;
using TodoAgent.Infrastructure.Persistence;
using TodoAgent.Infrastructure.Search;

namespace TodoAgent.Tests.Infrastructure;

public sealed class HybridSearchTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 10, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("C++ 音频内存")]
    [InlineData("foo\"bar")]
    [InlineData("NOT OR (test)")]
    [InlineData("a*b 100%")]
    public async Task Fts5Search_WithSpecialCharacters_ShouldNeverThrowSyntaxErrors(string query)
    {
        using var repo = new SqliteTodoRepository("Data Source=:memory:");
        await repo.InitializeAsync();
        await repo.AddAsync(TodoItem.Create("修复 C++ 音频内存泄漏", Now, notes: "foo\"bar 100%"));

        var results = await repo.SearchAsync(query);
        Assert.NotNull(results);
    }

    [Fact]
    public async Task HybridSearch_ShouldCombineFts5Bm25AndEmbeddingsWithRrfAndCacheVectors()
    {
        using var repo = new SqliteTodoRepository("Data Source=:memory:");
        await repo.InitializeAsync();

        var t1 = TodoItem.Create("升级 Kestrel HTTPS 局域网同步与证书指纹", Now, tags: ["security", "tls"]);
        var t2 = TodoItem.Create("压测 SQLite FTS5 BM25 相关性排序", Now, tags: ["sqlite", "search"]);
        var t3 = TodoItem.Create("买牛奶和面包", Now, tags: ["life"]);
        await repo.AddAsync(t1);
        await repo.AddAsync(t2);
        await repo.AddAsync(t3);

        var hybrid = new SqliteHybridSearchService(repo, new LocalHashEmbeddingProvider());

        var hits1 = await hybrid.SearchHybridAsync("Kestrel HTTPS 证书", limit: 5);
        Assert.NotEmpty(hits1);
        Assert.Equal(t1.Id, hits1[0].Task.Id);
        Assert.True(hits1[0].Score > 0);
        Assert.Equal("hybrid(bm25+vector)", hits1[0].MatchReason);

        // Second search reuses cached todo_embeddings rows cleanly.
        var hits2 = await hybrid.SearchHybridAsync("SQLite BM25", limit: 5);
        Assert.NotEmpty(hits2);
        Assert.Equal(t2.Id, hits2[0].Task.Id);
    }

    [Fact]
    public async Task SqliteBigramFts_IndexedTags_UnboundedSearchOver600Tasks_AndNonBlockingRemoteReadPath()
    {
        using var db = new TestDatabase();
        using var repo = db.Open();
        await repo.InitializeAsync();
        var now = DateTimeOffset.UtcNow;

        // Seed 620 tasks so the target sits near the tail of the table.
        var tailTask = TodoItem.Create(
            "实验室组会 AI 面试复盘",
            now.AddMinutes(-999),
            notes: "尾部索引检索校验",
            tags: ["special-tag", "ai"]);
        for (var i = 0; i < 619; i++)
        {
            await repo.AddAsync(TodoItem.Create($"常规工作项 {i:D4}", now.AddMinutes(-i), tags: ["bulk"]));
        }

        await repo.AddAsync(tailTask);

        // 2-char Chinese ("组会") and mixed short token ("AI 面试") use bigram FTS5 BM25.
        var cjkHits = await repo.SearchAsync("组会", limit: 10);
        Assert.Contains(cjkHits, t => t.Id == tailTask.Id);
        var mixedHits = await repo.SearchAsync("AI 面试", limit: 10);
        Assert.Contains(mixedHits, t => t.Id == tailTask.Id);

        // Indexed todo_tags lookup.
        var tagHits = await repo.QueryAsync(new TodoQuery(view: TodoViewFilter.All, tag: "special-tag"), DateOnly.FromDateTime(DateTime.UtcNow));
        Assert.Single(tagHits);
        Assert.Equal(tailTask.Id, tagHits[0].Id);

        // Full-corpus vector search finds the tail task.
        using var localHybrid = new SqliteHybridSearchService(repo, new LocalHashEmbeddingProvider());
        await localHybrid.WarmIndexAsync();
        var tailHybrid = await localHybrid.SearchHybridAsync("实验室组会 AI 面试复盘", limit: 5);
        Assert.Contains(tailHybrid, h => h.Task.Id == tailTask.Id);

        // Remote provider (IsLocalFast=false) does NOT block hot SearchAsync on slow remote batch indexing.
        var slowRemote = new SlowRemoteEmbeddingProvider(TimeSpan.FromSeconds(5));
        using var remoteHybrid = new SqliteHybridSearchService(repo, slowRemote);
        var sw = Stopwatch.StartNew();
        var fastHits = await remoteHybrid.SearchHybridAsync("组会", limit: 5);
        sw.Stop();
        Assert.Contains(fastHits, h => h.Task.Id == tailTask.Id);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"Hot search blocked for {sw.ElapsedMilliseconds}ms on remote provider!");
    }

    [Fact]
    public async Task SqliteHybridSearchService_CoexistsMultipleModels_AndDegradesGracefullyOnVectorFailure()
    {
        using var db = new TestDatabase();
        using var repo = db.Open();
        await repo.InitializeAsync();
        var now = DateTimeOffset.UtcNow;

        var task = TodoItem.Create("Refactor SQLite composite embedding key", now, notes: "multi-model test");
        await repo.AddAsync(task);

        // Populate two different embedding models for the exact same task_id.
        using var hashService = new SqliteHybridSearchService(repo, new LocalHashEmbeddingProvider());
        await hashService.WarmIndexAsync();
        var hashHits = await hashService.SearchHybridAsync("composite embedding");
        Assert.Contains(hashHits, h => h.Task.Id == task.Id);

        var secondModel = new ConstantEmbeddingProvider("custom-model-v2", [1f, 0f, 0f, 0f]);
        using var secondService = new SqliteHybridSearchService(repo, secondModel);
        await secondService.WarmIndexAsync();
        var secondHits = await secondService.SearchHybridAsync("composite embedding");
        Assert.Contains(secondHits, h => h.Task.Id == task.Id);

        // Both models coexist independently in todo_embeddings.
        var firstCache = await repo.LoadTaskEmbeddingsAsync("local-ngram-hash-256");
        var secondCache = await repo.LoadTaskEmbeddingsAsync("custom-model-v2");
        Assert.True(firstCache.ContainsKey(task.Id));
        Assert.True(secondCache.ContainsKey(task.Id));

        // Failing remote embedding provider degrades gracefully to BM25 results instead of throwing.
        using var failingService = new SqliteHybridSearchService(repo, new ThrowingEmbeddingProvider());
        var degradedHits = await failingService.SearchHybridAsync("composite embedding");
        Assert.Contains(degradedHits, h => h.Task.Id == task.Id);
        Assert.All(degradedHits, h => Assert.Equal("lexical-bm25", h.MatchReason));
    }

    [Fact]
    public async Task EmbeddingFinalTimeoutFallsBackToBm25_AndCallerCancellationStillPropagates()
    {
        using var repo = new SqliteTodoRepository("Data Source=:memory:");
        await repo.InitializeAsync();
        var task = TodoItem.Create("打印房租转账凭证", DateTimeOffset.UtcNow);
        await repo.AddAsync(task);
        var requests = 0;
        using var http = new HttpClient(new TestHttpHandler(async (_, token) =>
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

    private sealed class ConstantEmbeddingProvider(string modelName, float[] vector) : IEmbeddingProvider
    {
        public string ModelName { get; } = modelName;
        public int Dimensions => vector.Length;
        public Task<float[]> EmbedAsync(string text, CancellationToken cancellationToken = default) => Task.FromResult(vector);
    }

    private sealed class ThrowingEmbeddingProvider : IEmbeddingProvider
    {
        public string ModelName => "remote-broken-embedding";
        public int Dimensions => 4;
        public Task<float[]> EmbedAsync(string text, CancellationToken cancellationToken = default) =>
            throw new HttpRequestException("Simulated embedding endpoint outage");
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

    private sealed class SlowRemoteEmbeddingProvider(TimeSpan delay) : IEmbeddingProvider
    {
        public string ModelName => "remote-slow-embedding";
        public int Dimensions => 4;
        public bool IsLocalFast => false;

        public async Task<float[]> EmbedAsync(string text, CancellationToken cancellationToken = default)
        {
            await Task.Delay(delay, cancellationToken);
            return [1f, 0f, 0f, 0f];
        }
    }
}
