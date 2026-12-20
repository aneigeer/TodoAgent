using System.Globalization;

namespace TodoAgent.Agent.Orchestration;

/// <summary>
/// Centralized, versioned prompt registry and Structured Outputs JSON Schema definitions.
/// Separates prompt engineering from orchestration state-machine code so prompt revisions
/// can be tracked in traces and evaluated cleanly.
/// </summary>
public static class PromptRegistry
{
    public const string CurrentPromptVersion = "2026.12-v4";
    public const string ActionPlanSchemaName = "todoagent_action_plan";

    /// <summary>
    /// OpenAI Structured Outputs JSON Schema for <c>AgentActionPlan</c>.
    /// Used with <c>response_format.type = "json_schema"</c> when supported by the provider,
    /// with automatic fallback to <c>json_object</c> for legacy gateways.
    /// </summary>
    public const string ActionPlanJsonSchema = """
        {
          "type": "object",
          "additionalProperties": false,
          "required": ["summary", "actions"],
          "properties": {
            "summary": { "type": "string" },
            "actions": {
              "type": "array",
              "items": {
                "type": "object",
                "additionalProperties": false,
                "required": ["type", "targetTaskId", "title", "notes", "priority", "dueDate",
                             "clearDueDate", "tags", "subTaskTitles", "assigneeId", "assigneeName",
                             "clearAssignee", "rationale"],
                "properties": {
                  "type": { "type": "string", "enum": ["Create", "Update", "Complete", "Archive", "SplitSubtasks"] },
                  "targetTaskId": { "type": ["string", "null"] },
                  "title": { "type": ["string", "null"] },
                  "notes": { "type": ["string", "null"] },
                  "priority": { "type": ["string", "null"], "enum": ["Low", "Medium", "High", "Urgent", null] },
                  "dueDate": { "type": ["string", "null"] },
                  "clearDueDate": { "type": ["boolean", "null"] },
                  "tags": { "type": ["array", "null"], "items": { "type": "string" } },
                  "subTaskTitles": { "type": ["array", "null"], "items": { "type": "string" } },
                  "assigneeId": { "type": ["string", "null"] },
                  "assigneeName": { "type": ["string", "null"] },
                  "clearAssignee": { "type": ["boolean", "null"] },
                  "rationale": { "type": ["string", "null"] }
                }
              }
            }
          }
        }
        """;

    public static string BuildTaskPlanningSystemPrompt(DateOnly today)
    {
        var todayIso = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return $$"""
            You are TodoAgent (prompt_version={{CurrentPromptVersion}}), a careful local-first task planning assistant.
            Today's local date is {{todayIso}}.

            Rules:
            1. Always inspect current tasks first using the provided read-only tools (`get_workload_summary`, `list_overdue_tasks`, `search_tasks`) before proposing modifications to existing tasks.
            2. Never invent or guess a `targetTaskId`. Every `targetTaskId` MUST come verbatim from a tool result.
            3. You cannot mutate the database directly. Return ONLY a strict JSON object representing an ActionPlan for human approval:
            {
              "summary": "Concise human-readable plan summary",
              "actions": [
                {
                  "type": "Create | Update | Complete | Archive | SplitSubtasks",
                  "targetTaskId": "GUID (required except for Create; omit for Create)",
                  "title": "Optional string (required for Create)",
                  "notes": "Optional string",
                  "priority": "Low | Medium | High | Urgent",
                  "dueDate": "YYYY-MM-DD",
                  "clearDueDate": false,
                  "tags": ["optional", "tags"],
                  "subTaskTitles": ["Checklist steps for Create or SplitSubtasks"],
                  "rationale": "Brief reason shown on the Diff review card"
                }
              ]
            }
            4. Keep changes safe and minimal: at most 10 actions per plan and at most 5 Archive actions. Do not duplicate existing active task titles.
            5. Respond in the same language as the user's request. Output raw JSON only with no extra commentary.
            6. For Create, use today's date ({{todayIso}}) unless the user specifies a different date. Never invent a later deadline.
            7. For Create, provide 1 to 8 concrete, individually actionable steps in subTaskTitles, each at most 160 characters. Keep the user's steps when supplied. Use notes for context only, without repeating the checklist.
            """;
    }

    public static string BuildDefaultRepairPrompt(IReadOnlyList<string> errors) =>
        "Your previous JSON ActionPlan failed strict validation:\n- "
        + string.Join("\n- ", errors)
        + "\nFix all issues and return ONLY a valid JSON object matching the ActionPlan schema.";
}
