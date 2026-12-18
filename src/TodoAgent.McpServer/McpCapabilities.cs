using System.Text.Json;
using System.Text.Json.Nodes;
using TodoAgent.Agent.Llm;
using TodoAgent.Agent.Orchestration;
using TodoAgent.Agent.Tools;
using TodoAgent.Agent.Validation;

namespace TodoAgent.McpServer;

/// <summary>
/// Implements MCP tools, resources, and prompts catalogs and invocation handlers.
/// </summary>
internal sealed class McpCapabilities(TodoReadTools readTools, ActionPlanValidator validator)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public JsonObject BuildToolsList()
    {
        var toolsArray = new JsonArray();
        foreach (var def in readTools.Definitions)
        {
            toolsArray.Add(new JsonObject
            {
                ["name"] = def.Name,
                ["description"] = def.Description,
                ["inputSchema"] = JsonNode.Parse(def.ParametersSchemaJson) ?? new JsonObject(),
            });
        }

        toolsArray.Add(new JsonObject
        {
            ["name"] = "validate_action_plan",
            ["description"] = "Validate a candidate JSON ActionPlan against TodoAgent's deterministic safety guardrail without mutating the database.",
            ["inputSchema"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["plan_json"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["description"] = "Raw JSON ActionPlan string to validate against live task IDs and domain rules.",
                    },
                },
                ["required"] = new JsonArray("plan_json"),
            },
        });

        return new JsonObject { ["tools"] = toolsArray };
    }

    public static JsonObject BuildResourcesList() => new()
    {
        ["resources"] = new JsonArray
        {
            new JsonObject
            {
                ["uri"] = "todoagent://tasks/summary",
                ["name"] = "Workload Summary",
                ["description"] = "Live JSON summary of active, overdue, due-today, and high-priority tasks.",
                ["mimeType"] = "application/json",
            },
            new JsonObject
            {
                ["uri"] = "todoagent://tasks/overdue",
                ["name"] = "Overdue Tasks",
                ["description"] = "Live JSON list of currently overdue active tasks.",
                ["mimeType"] = "application/json",
            },
            new JsonObject
            {
                ["uri"] = "todoagent://schemas/action-plan",
                ["name"] = "ActionPlan JSON Schema",
                ["description"] = "Versioned JSON Schema contract enforced by ActionPlanValidator.",
                ["mimeType"] = "application/schema+json",
            },
        },
    };

    public static JsonObject BuildPromptsList() => new()
    {
        ["prompts"] = new JsonArray
        {
            new JsonObject
            {
                ["name"] = "overdue_triage",
                ["description"] = "Inspect overdue tasks via read-only tools and propose a safe reprioritization ActionPlan.",
            },
            new JsonObject
            {
                ["name"] = "split_complex_task",
                ["description"] = "Find the highest-priority complex task lacking subtasks and propose actionable SplitSubtasks.",
            },
        },
    };

    public async Task<(JsonObject? Result, int? ErrorCode, string? ErrorMessage)> HandleToolCallAsync(
        JsonElement paramsEl, CancellationToken cancellationToken)
    {
        if (!paramsEl.TryGetProperty("name", out var nameEl) || nameEl.ValueKind != JsonValueKind.String)
        {
            return (null, -32602, "Missing tool 'name' in tools/call.");
        }

        var toolName = nameEl.GetString() ?? string.Empty;
        var argsJson = paramsEl.TryGetProperty("arguments", out var argsEl) && argsEl.ValueKind == JsonValueKind.Object
            ? argsEl.GetRawText()
            : "{}";

        if (string.Equals(toolName, "validate_action_plan", StringComparison.Ordinal))
        {
            using var argsDoc = JsonDocument.Parse(argsJson);
            var planJson = argsDoc.RootElement.TryGetProperty("plan_json", out var pEl) && pEl.ValueKind == JsonValueKind.String
                ? pEl.GetString()
                : string.Empty;

            var validation = await validator.ValidateAsync(planJson, cancellationToken).ConfigureAwait(false);
            var payload = JsonSerializer.Serialize(new
            {
                isValid = validation.IsValid,
                actionCount = validation.Plan?.Actions.Count ?? 0,
                summary = validation.Plan?.Summary,
                errors = validation.Errors,
            }, JsonOptions);

            return (BuildToolContent(payload, isError: !validation.IsValid), null, null);
        }

        var result = await readTools
            .ExecuteAsync(new LlmToolCall($"mcp_{Guid.NewGuid():N}", toolName, argsJson), cancellationToken)
            .ConfigureAwait(false);
        return (BuildToolContent(result.JsonPayload, isError: !result.Succeeded), null, null);
    }

    public async Task<(JsonObject? Result, int? ErrorCode, string? ErrorMessage)> HandleResourceReadAsync(
        JsonElement paramsEl, CancellationToken cancellationToken)
    {
        if (!paramsEl.TryGetProperty("uri", out var uriEl) || uriEl.ValueKind != JsonValueKind.String)
        {
            return (null, -32602, "Missing 'uri' in resources/read.");
        }

        var uri = uriEl.GetString() ?? string.Empty;
        string text;
        var mimeType = "application/json";

        switch (uri)
        {
            case "todoagent://tasks/summary":
                text = (await readTools.ExecuteAsync(new LlmToolCall("res_summary", "get_workload_summary", "{}"), cancellationToken).ConfigureAwait(false)).JsonPayload;
                break;
            case "todoagent://tasks/overdue":
                text = (await readTools.ExecuteAsync(new LlmToolCall("res_overdue", "list_overdue_tasks", """{"limit":25}"""), cancellationToken).ConfigureAwait(false)).JsonPayload;
                break;
            case "todoagent://schemas/action-plan":
                text = PromptRegistry.ActionPlanJsonSchema;
                mimeType = "application/schema+json";
                break;
            default:
                return (null, -32002, $"Resource not found: {uri}");
        }

        return (new JsonObject
        {
            ["contents"] = new JsonArray
            {
                new JsonObject
                {
                    ["uri"] = uri,
                    ["mimeType"] = mimeType,
                    ["text"] = text,
                },
            },
        }, null, null);
    }

    public static (JsonObject? Result, int? ErrorCode, string? ErrorMessage) HandlePromptGet(JsonElement paramsEl)
    {
        if (!paramsEl.TryGetProperty("name", out var nameEl) || nameEl.ValueKind != JsonValueKind.String)
        {
            return (null, -32602, "Missing 'name' in prompts/get.");
        }

        var name = nameEl.GetString() ?? string.Empty;
        var userPrompt = name switch
        {
            "overdue_triage" => "Inspect overdue tasks using list_overdue_tasks and propose a safe ActionPlan to reprioritize and reschedule them.",
            "split_complex_task" => "Find the most complex active task without subtasks using search_tasks and propose actionable SplitSubtasks.",
            _ => null,
        };

        if (userPrompt is null)
        {
            return (null, -32602, $"Prompt not found: {name}");
        }

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        return (new JsonObject
        {
            ["description"] = $"TodoAgent prompt ({PromptRegistry.CurrentPromptVersion})",
            ["messages"] = new JsonArray
            {
                new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = new JsonObject
                    {
                        ["type"] = "text",
                        ["text"] = PromptRegistry.BuildTaskPlanningSystemPrompt(today) + "\n\nUser request: " + userPrompt,
                    },
                },
            },
        }, null, null);
    }

    private static JsonObject BuildToolContent(string text, bool isError) => new()
    {
        ["content"] = new JsonArray
        {
            new JsonObject { ["type"] = "text", ["text"] = text },
        },
        ["isError"] = isError,
    };
}
