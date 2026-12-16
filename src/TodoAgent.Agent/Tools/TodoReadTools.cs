using System.Globalization;
using System.Text.Json;
using TodoAgent.Agent.Llm;
using TodoAgent.Domain.Abstractions;
using TodoAgent.Domain.Models;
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
    private readonly TimeProvider _timeProvider;

    public TodoReadTools(ITodoReadRepository readRepository, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(readRepository);
        _readRepository = readRepository;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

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

        var tasks = await _readRepository
            .SearchAsync(query, limit, includeArchived, cancellationToken)
            .ConfigureAwait(false);

        var payload = JsonSerializer.Serialize(
            new
            {
                query,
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
            .GetWorkloadSummaryAsync(today, cancellationToken)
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
