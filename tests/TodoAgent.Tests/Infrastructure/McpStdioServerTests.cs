using System.Text.Json;
using TodoAgent.Agent.Llm;
using TodoAgent.Agent.Orchestration;
using TodoAgent.Agent.Tools;
using TodoAgent.Agent.Validation;
using TodoAgent.Domain.Abstractions;
using TodoAgent.Domain.Models;
using TodoAgent.Domain.Search;
using TodoAgent.Domain.Team;
using TodoAgent.Infrastructure.Persistence;
using TodoAgent.Infrastructure.Search;
using TodoAgent.McpServer;

namespace TodoAgent.Tests.Infrastructure;

public sealed class McpStdioServerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 10, 0, 0, TimeSpan.Zero);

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

        // initialize
        var initResp = await server.HandleLineAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}""");
        Assert.NotNull(initResp);
        using (var doc = JsonDocument.Parse(initResp))
        {
            Assert.Equal(McpStdioServer.ProtocolVersion, doc.RootElement.GetProperty("result").GetProperty("protocolVersion").GetString());
        }

        // tools/list includes read-only tools + validate_action_plan
        var listResp = await server.HandleLineAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}""");
        Assert.NotNull(listResp);
        Assert.Contains("search_tasks", listResp, StringComparison.Ordinal);
        Assert.Contains("validate_action_plan", listResp, StringComparison.Ordinal);

        // tools/call search_tasks uses hybrid RRF
        var searchResp = await server.HandleLineAsync("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"search_tasks","arguments":{"query":"MCP Server"}}}""");
        Assert.NotNull(searchResp);
        Assert.Contains("hybrid_rrf_bm25_vector", searchResp, StringComparison.Ordinal);
        Assert.Contains(existing.Id.ToString("D"), searchResp, StringComparison.Ordinal);

        // tools/call validate_action_plan blocks hallucinated ID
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

    [Fact]
    public async Task McpStdioServer_SupportsConcurrentDispatch_InitHandshake_Cancellation_ResourcesAndPrompts()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowRepo = new BlockingSearchRepository(gate.Task);
        var tools = new TodoReadTools(slowRepo, TimeProvider.System);
        var validator = new ActionPlanValidator(slowRepo);
        var server = new McpStdioServer(tools, validator, requireInitializeHandshake: true);

        // Rejects tools/list before initialize handshake (-32002).
        var preInit = await server.HandleLineAsync("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""");
        using (var doc = JsonDocument.Parse(preInit!))
        {
            Assert.Equal(-32002, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        }

        // Initialize handshake unlocks tools, resources, and prompts.
        var initResp = await server.HandleLineAsync("""{"jsonrpc":"2.0","id":2,"method":"initialize"}""");
        Assert.Contains("\"resources\"", initResp!);
        Assert.Contains("\"prompts\"", initResp!);

        var resList = await server.HandleLineAsync("""{"jsonrpc":"2.0","id":3,"method":"resources/list"}""");
        Assert.Contains("todoagent://schemas/action-plan", resList!);

        var resRead = await server.HandleLineAsync("""{"jsonrpc":"2.0","id":4,"method":"resources/read","params":{"uri":"todoagent://schemas/action-plan"}}""");
        Assert.Contains("SplitSubtasks", resRead!);

        var promptsList = await server.HandleLineAsync("""{"jsonrpc":"2.0","id":5,"method":"prompts/list"}""");
        Assert.Contains("overdue_triage", promptsList!);

        var promptGet = await server.HandleLineAsync("""{"jsonrpc":"2.0","id":6,"method":"prompts/get","params":{"name":"overdue_triage"}}""");
        Assert.Contains(PromptRegistry.CurrentPromptVersion, promptGet!);

        // Concurrent dispatch & notifications/cancelled: slow search does NOT block ping, and cancel aborts it!
        var slowCallTask = server.HandleLineAsync("""{"jsonrpc":"2.0","id":99,"method":"tools/call","params":{"name":"search_tasks","arguments":{"query":"slow"}}}""");
        var pingResp = await server.HandleLineAsync("""{"jsonrpc":"2.0","id":100,"method":"ping"}""");
        Assert.Contains("\"status\":\"ok\"", pingResp!);
        Assert.False(slowCallTask.IsCompleted);

        await server.HandleLineAsync("""{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":99}}""");
        var cancelledResp = await slowCallTask.WaitAsync(TimeSpan.FromSeconds(5));
        using (var doc = JsonDocument.Parse(cancelledResp!))
        {
            Assert.Equal(-32800, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        }
    }

    [Fact]
    public async Task McpStdioServer_ValidatesJsonRpcVersion_AndSurvivesInternalExceptionsWithMinus32603()
    {
        var throwingRepo = new ThrowingReadRepository();
        var readTools = new TodoReadTools(throwingRepo, TimeProvider.System);
        var validator = new ActionPlanValidator(throwingRepo);
        using var errWriter = new StringWriter();
        var server = new McpStdioServer(readTools, validator, errWriter);

        // Missing jsonrpc: "2.0" -> -32600
        var badRpc = await server.HandleLineAsync("""{"id":1,"method":"ping"}""");
        using (var doc = JsonDocument.Parse(badRpc!))
        {
            Assert.Equal(-32600, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        }

        // Unhandled repo exception during validate_action_plan -> -32603 (does NOT crash server!)
        var errResp = await server.HandleLineAsync(
            """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"validate_action_plan","arguments":{"plan_json":"{\"summary\":\"s\",\"actions\":[{\"type\":\"Complete\",\"targetTaskId\":\"11111111-1111-1111-1111-111111111111\"}]}"}}}""");
        using (var doc = JsonDocument.Parse(errResp!))
        {
            Assert.Equal(-32603, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        }

        Assert.Contains("Simulated database crash", errWriter.ToString());

        // Server remains alive for subsequent ping health check.
        var pingResp = await server.HandleLineAsync("""{"jsonrpc":"2.0","id":3,"method":"ping"}""");
        using (var doc = JsonDocument.Parse(pingResp!))
        {
            Assert.Equal("ok", doc.RootElement.GetProperty("result").GetProperty("status").GetString());
        }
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

    private sealed class ThrowingReadRepository : ITodoReadRepository
    {
        public Task<TodoItem?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Simulated database crash");
        public Task<IReadOnlyList<TodoItem>> GetByIdsAsync(IEnumerable<Guid> ids, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Simulated database crash");
        public Task<IReadOnlyList<TodoItem>> ListAllTasksAsync(CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Simulated database crash");
        public Task<IReadOnlyList<TodoItem>> QueryAsync(TodoQuery query, DateOnly today, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Simulated database crash");
        public Task<bool> HasActiveTitleAsync(string title, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);

        public Task<IReadOnlyList<TodoItem>> SearchAsync(string searchText, int limit = 50, bool includeArchived = false, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Simulated database crash");
        public Task<IReadOnlyList<TodoItem>> ListOverdueAsync(DateOnly today, int limit = 50, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Simulated database crash");
        public Task<IReadOnlyList<TodoItem>> ListTasksByAssigneeAsync(Guid assigneeId, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Simulated database crash");
        public Task<WorkloadSummary> GetWorkloadSummaryAsync(DateOnly today, Guid? assigneeId = null, CancellationToken cancellationToken = default, bool includeUnassigned = false) =>
            throw new InvalidOperationException("Simulated database crash");
        public Task<IReadOnlyList<TeamMember>> ListTeamMembersAsync(bool activeOnly = true, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Simulated database crash");
        public Task<TeamMember?> GetTeamMemberByIdAsync(Guid id, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Simulated database crash");
        public Task<IReadOnlyList<TeamMemberWorkload>> GetTeamWorkloadAsync(DateOnly today, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Simulated database crash");
    }

    private sealed class BlockingSearchRepository(Task blocker) : ITodoReadRepository
    {
        public Task<TodoItem?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) => Task.FromResult<TodoItem?>(null);
        public Task<IReadOnlyList<TodoItem>> GetByIdsAsync(IEnumerable<Guid> ids, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<TodoItem>>([]);
        public Task<IReadOnlyList<TodoItem>> ListAllTasksAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<TodoItem>>([]);
        public Task<IReadOnlyList<TodoItem>> QueryAsync(TodoQuery query, DateOnly today, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<TodoItem>>([]);
        public Task<bool> HasActiveTitleAsync(string title, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);

        public async Task<IReadOnlyList<TodoItem>> SearchAsync(string searchText, int limit = 50, bool includeArchived = false, CancellationToken cancellationToken = default)
        {
            await blocker.WaitAsync(cancellationToken);
            return [];
        }
        public Task<IReadOnlyList<TodoItem>> ListOverdueAsync(DateOnly today, int limit = 50, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<TodoItem>>([]);
        public Task<IReadOnlyList<TodoItem>> ListTasksByAssigneeAsync(Guid assigneeId, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<TodoItem>>([]);
        public Task<WorkloadSummary> GetWorkloadSummaryAsync(DateOnly today, Guid? assigneeId = null, CancellationToken cancellationToken = default, bool includeUnassigned = false) =>
            Task.FromResult(new WorkloadSummary(today, 0, 0, 0, 0, 0, 0, 0, 0, new Dictionary<TodoPriority, int>()));
        public Task<IReadOnlyList<TeamMember>> ListTeamMembersAsync(bool activeOnly = true, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<TeamMember>>([]);
        public Task<TeamMember?> GetTeamMemberByIdAsync(Guid id, CancellationToken cancellationToken = default) => Task.FromResult<TeamMember?>(null);
        public Task<IReadOnlyList<TeamMemberWorkload>> GetTeamWorkloadAsync(DateOnly today, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<TeamMemberWorkload>>([]);
    }
}
