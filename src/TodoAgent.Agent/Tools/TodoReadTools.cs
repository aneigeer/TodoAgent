using System.Globalization;
using System.Text.Json;
using TodoAgent.Agent.Llm;
using TodoAgent.Domain.Abstractions;
using TodoAgent.Domain.Models;
using TodoAgent.Domain.Search;
using TodoAgent.Domain.Validation;

namespace TodoAgent.Agent.Tools;

public sealed record ToolExecutionResult(
    bool Succeeded,
    string JsonPayload,
    string OutputSummary);

/// <summary>
/// Read-only toolset exposed to the planning agent.
/// Compile-time dependency on <see cref="ITodoReadRepository"/> makes silent database mutation structurally impossible.
/// </summary>
public sealed class TodoReadTools
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly ITodoReadRepository _readRepository;
    private readonly IHybridSearchService? _hybridSearch;
    private readonly TimeProvider _timeProvider;

    public TodoReadTools(
        ITodoReadRepository readRepository,
        TimeProvider? timeProvider = null,
        IHybridSearchService? hybridSearch = null)
    {
        ArgumentNullException.ThrowIfNull(readRepository);
        _readRepository = readRepository;
        _hybridSearch = hybridSearch;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    internal ITodoReadRepository ReadRepository => _readRepository;

    public IReadOnlyList<LlmToolDefinition> Definitions { get; } =
    [
        new LlmToolDefinition(
            Name: "search_tasks",
            Description: "Search existing tasks by keyword (empty query lists recent active tasks). Read-only.",
            ParametersSchemaJson: """
                {
                  "type": "object",
                  "properties": {
                    "query": { "type": "string", "description": "Keyword to match against title, notes, and tags. Use empty string to list recent tasks." },
                    "include_archived": { "type": "boolean", "description": "Whether to include archived tasks. Defaults to false." },
                    "limit": { "type": "integer", "minimum": 1, "maximum": 100, "description": "Maximum number of tasks to return. Defaults to 25." }
                  },
                  "required": ["query"]
                }
                """),
        new LlmToolDefinition(
            Name: "list_overdue_tasks",
            Description: "List active tasks whose due date is strictly earlier than today. Read-only.",
            ParametersSchemaJson: """
                {
                  "type": "object",
                  "properties": {
                    "limit": { "type": "integer", "minimum": 1, "maximum": 100, "description": "Maximum number of overdue tasks to return. Defaults to 25." }
                  }
                }
                """),
        new LlmToolDefinition(
            Name: "get_workload_summary",
            Description: "Get aggregate task counts (active, due today, overdue, completed, priority breakdown). Read-only.",
            ParametersSchemaJson: """
                {
                  "type": "object",
                  "properties": {}
                }
                """),
        new LlmToolDefinition(
            Name: "list_team_members",
            Description: "List active team members with their role (Leader/Member) and skill tags. Read-only.",
            ParametersSchemaJson: """
                {
                  "type": "object",
                  "properties": {}
                }
                """),
        new LlmToolDefinition(
            Name: "get_team_workload",
            Description: "Get per-member active, overdue, urgent/high, and completed task counts plus skills for workload-balanced delegation. Read-only.",
            ParametersSchemaJson: """
                {
                  "type": "object",
                  "properties": {}
                }
                """),
    ];

    public async Task<ToolExecutionResult> ExecuteAsync(
        LlmToolCall toolCall,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(toolCall);

        try
        {
            return toolCall.Name switch
            {
                "search_tasks" => await ExecuteSearchTasksAsync(toolCall.ArgumentsJson, cancellationToken).ConfigureAwait(false),
                "list_overdue_tasks" => await ExecuteListOverdueAsync(toolCall.ArgumentsJson, cancellationToken).ConfigureAwait(false),
                "get_workload_summary" => await ExecuteWorkloadSummaryAsync(cancellationToken).ConfigureAwait(false),
                "list_team_members" => await ExecuteListTeamMembersAsync(cancellationToken).ConfigureAwait(false),
                "get_team_workload" => await ExecuteTeamWorkloadAsync(cancellationToken).ConfigureAwait(false),
                _ => new ToolExecutionResult(
                    Succeeded: false,
                    JsonPayload: JsonSerializer.Serialize(new { error = $"Tool '{toolCall.Name}' is not permitted or does not exist. Only read-only tools are available." }, JsonOptions),
                    OutputSummary: $"Blocked unknown/disallowed tool '{toolCall.Name}'"),
            };
        }
        catch (Exception ex) when (ex is JsonException or DomainException)
        {
            return new ToolExecutionResult(
                Succeeded: false,
                JsonPayload: JsonSerializer.Serialize(new { error = ex.Message }, JsonOptions),
                OutputSummary: $"Tool error: {ex.Message}");
        }
    }

    private async Task<ToolExecutionResult> ExecuteSearchTasksAsync(
        string argumentsJson,
        CancellationToken cancellationToken)
    {
        var query = string.Empty;
        var includeArchived = false;
        var limit = 25;

        if (!string.IsNullOrWhiteSpace(argumentsJson))
        {
            using var doc = JsonDocument.Parse(argumentsJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (doc.RootElement.TryGetProperty("query", out var qEl) && qEl.ValueKind == JsonValueKind.String)
                {
                    query = qEl.GetString() ?? string.Empty;
                }

                if (doc.RootElement.TryGetProperty("include_archived", out var archEl)
                    && archEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    includeArchived = archEl.GetBoolean();
                }

                if (doc.RootElement.TryGetProperty("limit", out var limEl) && limEl.TryGetInt32(out var parsedLimit))
                {
                    limit = Math.Clamp(parsedLimit, 1, 100);
                }
            }
        }

        if (_hybridSearch is not null && !string.IsNullOrWhiteSpace(query))
        {
            var hits = await _hybridSearch
                .SearchHybridAsync(query, limit, includeArchived, cancellationToken)
                .ConfigureAwait(false);

            var hybridPayload = JsonSerializer.Serialize(
                new
                {
                    query,
                    mode = "hybrid_rrf_bm25_vector",
                    count = hits.Count,
                    tasks = hits.Select(h => new
                    {
                        score = h.Score,
                        lexicalScore = h.LexicalScore,
                        vectorScore = h.VectorScore,
                        matchReason = h.MatchReason,
                        task = ProjectTask(h.Task),
                    }).ToList(),
                },
                JsonOptions);

            return new ToolExecutionResult(
                Succeeded: true,
                JsonPayload: hybridPayload,
                OutputSummary: $"Hybrid RRF returned {hits.Count} task(s) (query=\"{query}\")");
        }

        var tasks = await _readRepository
            .SearchAsync(query, limit, includeArchived, cancellationToken)
            .ConfigureAwait(false);

        var payload = JsonSerializer.Serialize(
            new
            {
                query,
                mode = "lexical_bm25",
                count = tasks.Count,
                tasks = tasks.Select(ProjectTask).ToList(),
            },
            JsonOptions);

        return new ToolExecutionResult(
            Succeeded: true,
            JsonPayload: payload,
            OutputSummary: $"Returned {tasks.Count} tasks (query=\"{query}\")");
    }

    private async Task<ToolExecutionResult> ExecuteListOverdueAsync(
        string argumentsJson,
        CancellationToken cancellationToken)
    {
        var limit = 25;
        if (!string.IsNullOrWhiteSpace(argumentsJson))
        {
            using var doc = JsonDocument.Parse(argumentsJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("limit", out var limEl)
                && limEl.TryGetInt32(out var parsedLimit))
            {
                limit = Math.Clamp(parsedLimit, 1, 100);
            }
        }

        var today = DomainRules.GetLocalToday(_timeProvider);
        var overdue = await _readRepository
            .ListOverdueAsync(today, limit, cancellationToken)
            .ConfigureAwait(false);

        var payload = JsonSerializer.Serialize(
            new
            {
                asOfDate = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                count = overdue.Count,
                tasks = overdue.Select(ProjectTask).ToList(),
            },
            JsonOptions);

        return new ToolExecutionResult(
            Succeeded: true,
            JsonPayload: payload,
            OutputSummary: $"Found {overdue.Count} overdue tasks as of {today:yyyy-MM-dd}");
    }

    private async Task<ToolExecutionResult> ExecuteWorkloadSummaryAsync(CancellationToken cancellationToken)
    {
        var today = DomainRules.GetLocalToday(_timeProvider);
        var summary = await _readRepository
            .GetWorkloadSummaryAsync(today, assigneeId: null, cancellationToken)
            .ConfigureAwait(false);

        var payload = JsonSerializer.Serialize(
            new
            {
                asOfDate = summary.AsOfDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                summary.TotalActiveCount,
                summary.PendingCount,
                summary.InProgressCount,
                summary.DueTodayCount,
                summary.OverdueCount,
                summary.CompletedCount,
                summary.ArchivedCount,
                summary.HighOrUrgentActiveCount,
            },
            JsonOptions);

        return new ToolExecutionResult(
            Succeeded: true,
            JsonPayload: payload,
            OutputSummary: $"Active={summary.TotalActiveCount}, Today={summary.DueTodayCount}, Overdue={summary.OverdueCount}");
    }

    private async Task<ToolExecutionResult> ExecuteListTeamMembersAsync(CancellationToken cancellationToken)
    {
        var members = await _readRepository
            .ListTeamMembersAsync(activeOnly: true, cancellationToken)
            .ConfigureAwait(false);

        var payload = JsonSerializer.Serialize(
            new
            {
                count = members.Count,
                members = members.Select(m => new
                {
                    id = m.Id.ToString("D"),
                    name = m.Name,
                    role = m.Role.ToString(),
                    skills = m.Skills,
                }).ToList(),
            },
            JsonOptions);

        return new ToolExecutionResult(
            Succeeded: true,
            JsonPayload: payload,
            OutputSummary: $"Listed {members.Count} active team member(s)");
    }

    private async Task<ToolExecutionResult> ExecuteTeamWorkloadAsync(CancellationToken cancellationToken)
    {
        var today = DomainRules.GetLocalToday(_timeProvider);
        var workloads = await _readRepository
            .GetTeamWorkloadAsync(today, cancellationToken)
            .ConfigureAwait(false);

        var payload = JsonSerializer.Serialize(
            new
            {
                asOfDate = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                members = workloads.Select(w => new
                {
                    id = w.MemberId.ToString("D"),
                    name = w.MemberName,
                    role = w.Role.ToString(),
                    skills = w.Skills,
                    activeCount = w.ActiveCount,
                    overdueCount = w.OverdueCount,
                    urgentOrHighCount = w.UrgentOrHighCount,
                    completedCount = w.CompletedCount,
                    loadScore = w.LoadScore,
                }).ToList(),
            },
            JsonOptions);

        var summaryText = workloads.Count == 0
            ? "No team members configured"
            : string.Join(", ", workloads.Select(w => $"{w.MemberName}:{w.ActiveCount}"));

        return new ToolExecutionResult(
            Succeeded: true,
            JsonPayload: payload,
            OutputSummary: $"Workload [{summaryText}]");
    }

    private static object ProjectTask(TodoItem item) => new
    {
        id = item.Id.ToString("D"),
        title = item.Title,
        notes = item.Notes.Length > 200 ? item.Notes[..200] + "..." : item.Notes,
        status = item.Status.ToString(),
        priority = item.Priority.ToString(),
        dueDate = item.DueDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        tags = item.Tags,
        subtaskCount = item.SubTasks.Count,
        completedSubtaskCount = item.SubTasks.Count(s => s.IsCompleted),
        updatedAt = item.UpdatedAt.ToString("O", CultureInfo.InvariantCulture),
    };
}
