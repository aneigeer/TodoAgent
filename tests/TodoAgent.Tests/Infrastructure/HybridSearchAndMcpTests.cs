using System.Text.Json;
using TodoAgent.Agent.Tools;
using TodoAgent.Agent.Validation;
using TodoAgent.Domain.Models;
using TodoAgent.Infrastructure.Persistence;
using TodoAgent.Infrastructure.Search;
using TodoAgent.McpServer;

namespace TodoAgent.Tests.Infrastructure;

public sealed class HybridSearchAndMcpTests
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
    public async Task McpStdioServer_ShouldServeInitializeToolsListHybridSearchAndGuardrailValidation()
    {
        using var repo = new SqliteTodoRepository("Data Source=:memory:");
        await repo.InitializeAsync();
        var existing = TodoItem.Create("实现 MCP Server 只读工具协议", Now, tags: ["mcp", "agent"]);
        await repo.AddAsync(existing);

        var hybrid = new SqliteHybridSearchService(repo);
        var readTools = new TodoReadTools(repo, TimeProvider.System, hybrid);
        var validator = new ActionPlanValidator(repo);
        var server = new McpStdioServer(readTools, validator);

        // 1. initialize
        var initResp = await server.HandleLineAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}""");
        Assert.NotNull(initResp);
        using (var doc = JsonDocument.Parse(initResp))
        {
            Assert.Equal(McpStdioServer.ProtocolVersion, doc.RootElement.GetProperty("result").GetProperty("protocolVersion").GetString());
        }

        // 2. tools/list includes read-only tools + validate_action_plan
        var listResp = await server.HandleLineAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}""");
        Assert.NotNull(listResp);
        Assert.Contains("search_tasks", listResp, StringComparison.Ordinal);
        Assert.Contains("validate_action_plan", listResp, StringComparison.Ordinal);

        // 3. tools/call search_tasks uses hybrid RRF
        var searchResp = await server.HandleLineAsync("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"search_tasks","arguments":{"query":"MCP Server"}}}""");
        Assert.NotNull(searchResp);
        Assert.Contains("hybrid_rrf_bm25_vector", searchResp, StringComparison.Ordinal);
        Assert.Contains(existing.Id.ToString("D"), searchResp, StringComparison.Ordinal);

        // 4. tools/call validate_action_plan blocks hallucinated ID
        var badPlan = $$"""{"summary":"Bad","actions":[{"type":"Complete","targetTaskId":"{{Guid.NewGuid()}}"}]}""";
        var badCall = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 4,
            method = "tools/call",
            @params = new { name = "validate_action_plan", arguments = new { plan_json = badPlan } },
        });
        var badResp = await server.HandleLineAsync(badCall);
        Assert.NotNull(badResp);
        Assert.Contains("\"isError\":true", badResp, StringComparison.Ordinal);
        Assert.Contains("does not exist", badResp, StringComparison.OrdinalIgnoreCase);
    }
}
