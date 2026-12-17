using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using TodoAgent.Agent.Orchestration;
using TodoAgent.Domain.Team;
using TodoAgent.Domain.Validation;

namespace TodoAgent.Agent.Llm;

/// <summary>
/// Deterministic, zero-API-key local planning engine that participates in the real multi-turn tool calling
/// protocol and generates grounded ActionPlans referencing live SQLite tasks.
/// </summary>
public sealed class DemoLlmClient : ILlmClient
{
    private readonly TimeProvider _timeProvider;

    public DemoLlmClient(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public string ModeName => "Demo (Local Engine)";

    public string ModelName => "demo-planner-v1";

    public Task<LlmCompletionResponse> CompleteAsync(
        LlmCompletionRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        var systemPrompt = request.Messages
            .FirstOrDefault(m => m.Role == LlmRole.System)?.Content ?? string.Empty;
        var userPrompt = request.Messages
            .FirstOrDefault(m => m.Role == LlmRole.User)?.Content ?? string.Empty;

        var toolMessages = request.Messages.Where(m => m.Role == LlmRole.Tool).ToList();
        var promptEstimate = EstimateTokens(request.Messages);
        var today = DomainRules.GetLocalToday(_timeProvider);

        // Mode 1: Note checklist extraction via unified ILlmClient contract.
        if (systemPrompt.Contains("""{"items":["step"]}""", StringComparison.Ordinal))
        {
            var items = NoteChecklistPlanner.ExtractLines(userPrompt).ToArray();
            var checklistJson = JsonSerializer.Serialize(new { items });
            return Task.FromResult(new LlmCompletionResponse(
                Content: checklistJson,
                ToolCalls: [],
                ModelName: ModelName,
                Usage: new LlmUsage(promptEstimate, EstimateTextTokens(checklistJson), IsEstimated: true),
                FinishReason: "stop"));
        }

        // Mode 2: Meeting transcript extraction via unified ILlmClient contract.
        if (userPrompt.Contains("<meeting_transcript>", StringComparison.Ordinal))
        {
            var transcript = ExtractXmlTag(userPrompt, "meeting_transcript") ?? userPrompt;
            var teamMembers = ParseTeamMembersFromSystemPrompt(systemPrompt);
            var meetingJson = MeetingTranscriptPlanner.BuildDemoPlanJson(transcript.Trim(), today, teamMembers);
            return Task.FromResult(new LlmCompletionResponse(
                Content: meetingJson,
                ToolCalls: [],
                ModelName: ModelName,
                Usage: new LlmUsage(promptEstimate, EstimateTextTokens(meetingJson), IsEstimated: true),
                FinishReason: "stop"));
        }

        // Mode 3: Team delegation via standard multi-turn Tool Calling (get_team_workload).
        if (systemPrompt.Contains("Team Delegation Planner", StringComparison.Ordinal))
        {
            if (toolMessages.Count == 0)
            {
                var delegationCalls = new List<LlmToolCall>
                {
                    new("demo_delegation_1", "get_team_workload", "{}"),
                };
                var callEstimate = delegationCalls.Sum(c => EstimateTextTokens(c.Name + c.ArgumentsJson));
                return Task.FromResult(new LlmCompletionResponse(
                    Content: null,
                    ToolCalls: delegationCalls,
                    ModelName: ModelName,
                    Usage: new LlmUsage(promptEstimate, callEstimate, IsEstimated: true),
                    FinishReason: "tool_calls"));
            }

            var workloadPayload = toolMessages.LastOrDefault(m => m.ToolName == "get_team_workload")?.Content ?? "{}";
            var members = TeamDelegationPlanner.ParseWorkloadSnapshots(workloadPayload);
            var leaderName = ExtractLeaderNameFromSystemPrompt(systemPrompt);
            var delegationJson = members.Count == 0
                ? """{"summary":"当前团队还没有配置成员。","actions":[]}"""
                : TeamDelegationPlanner.BuildDemoDelegationJson(userPrompt.Trim(), leaderName, members, today);

            return Task.FromResult(new LlmCompletionResponse(
                Content: delegationJson,
                ToolCalls: [],
                ModelName: ModelName,
                Usage: new LlmUsage(promptEstimate, EstimateTextTokens(delegationJson), IsEstimated: true),
                FinishReason: "stop"));
        }

        // Mode 4: Standard task planning multi-turn Tool Calling.
        if (toolMessages.Count == 0)
        {
            var calls = BuildInitialToolCalls(userPrompt);
            var toolEstimate = calls.Sum(c => EstimateTextTokens(c.Name + c.ArgumentsJson));
            return Task.FromResult(new LlmCompletionResponse(
                Content: null,
                ToolCalls: calls,
                ModelName: ModelName,
                Usage: new LlmUsage(promptEstimate, toolEstimate, IsEstimated: true),
                FinishReason: "tool_calls"));
        }

        var overdueTasks = ParseTasksFromTool(toolMessages, "list_overdue_tasks");
        var allTasks = ParseTasksFromTool(toolMessages, "search_tasks");
        var planJson = BuildGroundedPlanJson(userPrompt, today, overdueTasks, allTasks);

        return Task.FromResult(new LlmCompletionResponse(
            Content: planJson,
            ToolCalls: [],
            ModelName: ModelName,
            Usage: new LlmUsage(promptEstimate, EstimateTextTokens(planJson), IsEstimated: true),
            FinishReason: "stop"));
    }

    private static string? ExtractXmlTag(string text, string tagName)
    {
        var startTag = $"<{tagName}>";
        var endTag = $"</{tagName}>";
        var start = text.IndexOf(startTag, StringComparison.Ordinal);
        var end = text.IndexOf(endTag, StringComparison.Ordinal);
        if (start < 0 || end <= start)
        {
            return null;
        }

        return text[(start + startTag.Length)..end];
    }

    private static string ExtractLeaderNameFromSystemPrompt(string systemPrompt)
    {
        const string marker = "acting for Leader \"";
        var start = systemPrompt.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0) return "领导";
        var end = systemPrompt.IndexOf('"', start + marker.Length);
        return end > start + marker.Length ? systemPrompt[(start + marker.Length)..end] : "领导";
    }

    private static IReadOnlyList<TeamMember> ParseTeamMembersFromSystemPrompt(string systemPrompt)
    {
        var json = ExtractXmlTag(systemPrompt, "team_members_json");
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        var list = new List<TeamMember>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return list;
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                if (!el.TryGetProperty("id", out var idEl) || !Guid.TryParse(idEl.GetString(), out var id)) continue;
                var name = el.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? string.Empty : string.Empty;
                var roleStr = el.TryGetProperty("role", out var rEl) ? rEl.GetString() ?? "Member" : "Member";
                var role = Enum.TryParse<TeamRole>(roleStr, ignoreCase: true, out var parsedRole) ? parsedRole : TeamRole.Member;
                var skills = new List<string>();
                if (el.TryGetProperty("skills", out var sEl) && sEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var s in sEl.EnumerateArray())
                    {
                        if (s.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(s.GetString()))
                        {
                            skills.Add(s.GetString()!);
                        }
                    }
                }

                if (!string.IsNullOrWhiteSpace(name))
                {
                    list.Add(TeamMember.Rehydrate(id, name, role, skills, isActive: true, DateTimeOffset.UtcNow));
                }
            }
        }
        catch (JsonException)
        {
            // Ignore malformed context block.
        }

        return list;
    }

    private static List<LlmToolCall> BuildInitialToolCalls(string userPrompt)
    {
        if (IsSplitIntent(userPrompt))
        {
            return
            [
                new LlmToolCall("demo_call_1", "get_workload_summary", "{}"),
                new LlmToolCall("demo_call_2", "search_tasks", """{"query":"","include_archived":false,"limit":30}"""),
            ];
        }

        return
        [
            new LlmToolCall("demo_call_1", "get_workload_summary", "{}"),
            new LlmToolCall("demo_call_2", "list_overdue_tasks", """{"limit":20}"""),
            new LlmToolCall("demo_call_3", "search_tasks", """{"query":"","include_archived":false,"limit":30}"""),
        ];
    }

    private static string BuildGroundedPlanJson(
        string userPrompt,
        DateOnly today,
        List<ToolTaskSnapshot> overdueTasks,
        List<ToolTaskSnapshot> allTasks)
    {
        if (IsSplitIntent(userPrompt))
        {
            return BuildSplitSubtasksPlan(userPrompt, today, allTasks);
        }

        if (IsOverdueOrTriageIntent(userPrompt))
        {
            return BuildOverdueTriagePlan(today, overdueTasks, allTasks);
        }

        if (IsCompleteIntent(userPrompt))
        {
            var matched = FindBestMatchingActiveTask(userPrompt, allTasks);
            if (matched is not null)
            {
                var completePlan = new JsonObject
                {
                    ["summary"] = $"将匹配到的任务「{matched.Title}」标记为已完成。",
                    ["actions"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["type"] = "Complete",
                            ["targetTaskId"] = matched.Id,
                            ["rationale"] = "根据你的指令，将该任务状态流转为 Completed。",
                        },
                    },
                };
                return completePlan.ToJsonString();
            }
        }

        return BuildCreateOrSmartPlan(userPrompt, today);
    }

    private static string BuildOverdueTriagePlan(
        DateOnly today,
        List<ToolTaskSnapshot> overdueTasks,
        List<ToolTaskSnapshot> allTasks)
    {
        var actions = new JsonArray();

        if (overdueTasks.Count > 0)
        {
            var orderedOverdue = overdueTasks
                .OrderByDescending(t => t.PriorityRank)
                .ThenBy(t => t.DueDate ?? "9999-12-31", StringComparer.Ordinal)
                .Take(4)
                .ToList();

            for (var i = 0; i < orderedOverdue.Count; i++)
            {
                var task = orderedOverdue[i];
                var targetDate = i == 0 ? today : today.AddDays(1);
                var nextPriority = i == 0 ? "Urgent" : (task.PriorityRank < 2 ? "High" : task.Priority);

                actions.Add(new JsonObject
                {
                    ["type"] = "Update",
                    ["targetTaskId"] = task.Id,
                    ["priority"] = nextPriority,
                    ["dueDate"] = targetDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    ["rationale"] = i == 0
                        ? $"已逾期（原截止 {task.DueDate}），提升为 Urgent 并排入今日优先完成。"
                        : $"已逾期（原截止 {task.DueDate}），错峰重排到明日并拉高关注度，避免今日过载。",
                });
            }

            // Also ensure a quick 15-min review checkpoint exists if none mentions 复盘/review.
            var hasReview = allTasks.Any(t =>
                t.IsActive && (t.Title.Contains("复盘", StringComparison.OrdinalIgnoreCase)
                               || t.Title.Contains("review", StringComparison.OrdinalIgnoreCase)));
            if (!hasReview && actions.Count < 5)
            {
                actions.Add(new JsonObject
                {
                    ["type"] = "Create",
                    ["title"] = "晚间 15 分钟进度回顾与明日排期",
                    ["notes"] = "检查今日重排的逾期任务完成度，确认明日阻塞项。",
                    ["priority"] = "Medium",
                    ["dueDate"] = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    ["tags"] = new JsonArray("review", "planning"),
                    ["rationale"] = "补充轻量化日终检查点，防止任务再次滚雪球逾期。",
                });
            }

            var plan = new JsonObject
            {
                ["summary"] = $"检测到 {overdueTasks.Count} 条逾期任务，建议分批重排截止日期并聚焦今日最高优先级事项。",
                ["actions"] = actions,
            };
            return plan.ToJsonString();
        }

        // No overdue tasks: focus on top active task.
        var topActive = allTasks
            .Where(t => t.IsActive)
            .OrderByDescending(t => t.PriorityRank)
            .FirstOrDefault();

        if (topActive is not null)
        {
            actions.Add(new JsonObject
            {
                ["type"] = "Update",
                ["targetTaskId"] = topActive.Id,
                ["priority"] = "Urgent",
                ["dueDate"] = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ["rationale"] = "当前无逾期积压，建议聚焦此核心任务并将其锁定为今日首要交付。",
            });
        }
        else
        {
            actions.Add(new JsonObject
            {
                ["type"] = "Create",
                ["title"] = "规划本周三个核心交付目标",
                ["priority"] = "High",
                ["dueDate"] = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ["tags"] = new JsonArray("planning"),
                ["rationale"] = "当前待办列表为空，建议先确立本周最关键的 3 项结果。",
            });
        }

        return new JsonObject
        {
            ["summary"] = "当前没有逾期任务，已为你梳理今日最值得投入的核心任务。",
            ["actions"] = actions,
        }.ToJsonString();
    }

    private static string BuildSplitSubtasksPlan(
        string userPrompt,
        DateOnly today,
        List<ToolTaskSnapshot> allTasks)
    {
        var activeTasks = allTasks.Where(t => t.IsActive).ToList();
        var target = FindBestMatchingActiveTask(userPrompt, activeTasks)
            ?? activeTasks
                .OrderBy(t => t.SubtaskCount)
                .ThenByDescending(t => t.PriorityRank)
                .ThenByDescending(t => t.Title.Length + t.Notes.Length)
                .FirstOrDefault();

        var actions = new JsonArray();
        if (target is not null)
        {
            var subtasks = GenerateSubtasksForTask(target);
            var subtasksJson = new JsonArray();
            foreach (var sub in subtasks)
            {
                subtasksJson.Add(sub);
            }

            actions.Add(new JsonObject
            {
                ["type"] = "SplitSubtasks",
                ["targetTaskId"] = target.Id,
                ["subTaskTitles"] = subtasksJson,
                ["rationale"] = $"将「{target.Title}」拆解为 {subtasks.Length} 个 30~60 分钟可独立验收的步骤。",
            });

            if (target.DueDate is null || target.PriorityRank < 2)
            {
                var updateAction = new JsonObject
                {
                    ["type"] = "Update",
                    ["targetTaskId"] = target.Id,
                    ["priority"] = "High",
                    ["rationale"] = "为拆解后的核心任务明确高优先级与目标节奏。",
                };
                if (target.DueDate is null)
                {
                    updateAction["dueDate"] = today.AddDays(3).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                }

                actions.Add(updateAction);
            }

            return new JsonObject
            {
                ["summary"] = $"已选定复杂任务「{target.Title}」，建议拆分为 {subtasks.Length} 个可执行子任务。",
                ["actions"] = actions,
            }.ToJsonString();
        }

        actions.Add(new JsonObject
        {
            ["type"] = "Create",
            ["title"] = "搭建 AI Agent 任务规划工作流原型",
            ["priority"] = "High",
            ["dueDate"] = today.AddDays(2).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["tags"] = new JsonArray("agent", "prototype"),
            ["subTaskTitles"] = new JsonArray(
                "定义只读 Tools 的 JSON Schema 契约",
                "实现确定性 Validator 拦截非法变更",
                "补充边界用例验证失败重试与回滚"),
            ["rationale"] = "当前无可拆解的活跃任务，先创建一个带子任务清单的示例任务。",
        });

        return new JsonObject
        {
            ["summary"] = "当前没有活跃任务，已为你生成一个包含子任务拆解的起步计划。",
            ["actions"] = actions,
        }.ToJsonString();
    }

    private static string BuildCreateOrSmartPlan(string userPrompt, DateOnly today)
    {
        var cleaned = userPrompt.Trim();
        if (cleaned.Length > 80)
        {
            cleaned = cleaned[..80].Trim();
        }

        if (string.IsNullOrWhiteSpace(cleaned))
        {
            cleaned = "整理今日待办与重点目标";
        }

        var priority = cleaned.Contains("紧急", StringComparison.OrdinalIgnoreCase)
                       || cleaned.Contains("urgent", StringComparison.OrdinalIgnoreCase)
            ? "Urgent"
            : cleaned.Contains("重要", StringComparison.OrdinalIgnoreCase)
              || cleaned.Contains("high", StringComparison.OrdinalIgnoreCase)
                ? "High"
                : "Medium";

        var dueDate = cleaned.Contains("明天", StringComparison.OrdinalIgnoreCase)
                      || cleaned.Contains("tomorrow", StringComparison.OrdinalIgnoreCase)
            ? today.AddDays(1)
            : today;

        return new JsonObject
        {
            ["summary"] = $"已将你的想法整理为结构化待办任务（优先级 {priority}，目标日期 {dueDate:yyyy-MM-dd}）。",
            ["actions"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "Create",
                    ["title"] = cleaned,
                    ["notes"] = "由 TodoAgent Demo 本地规划引擎自动整理，确认前可自由勾选或修改。",
                    ["priority"] = priority,
                    ["dueDate"] = dueDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    ["tags"] = new JsonArray("ai-planned"),
                    ["rationale"] = "把自然语言指令转为包含优先级与截止日期的可执行任务。",
                },
            },
        }.ToJsonString();
    }

    private static string[] GenerateSubtasksForTask(ToolTaskSnapshot task)
    {
        var combined = $"{task.Title} {task.Notes}";
        if (combined.Contains("MCP", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("Agent", StringComparison.OrdinalIgnoreCase))
        {
            return
            [
                "梳理只读 Tools 与写操作的权限隔离清单",
                "定义 MCP Server Resource / Tool Schema 草案",
                "设计上下文压缩与长任务 Trace 采样策略",
                "准备 5 条离线评测用例验证门禁拦截率",
            ];
        }

        if (combined.Contains("周报", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("复盘", StringComparison.OrdinalIgnoreCase))
        {
            return
            [
                "汇总本周已完成任务与核心指标",
                "提炼 2 个关键阻塞点与应对方案",
                "确认下周 Top 3 优先级目标并发送",
            ];
        }

        if (combined.Contains("文档", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("架构", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("Avalonia", StringComparison.OrdinalIgnoreCase))
        {
            return
            [
                "明确边界范围与 Non-Goals 清单",
                "补齐核心模块架构图与关键 ADR 决策记录",
                "在全新环境执行编译测试验证文档步骤",
            ];
        }

        return
        [
            "明确完成标准与输入依赖",
            "完成核心主干实现或初稿",
            "自测边界条件并修补遗漏项",
            "整理输出并标记交付",
        ];
    }

    private static ToolTaskSnapshot? FindBestMatchingActiveTask(string prompt, List<ToolTaskSnapshot> tasks)
    {
        var active = tasks.Where(t => t.IsActive).ToList();
        if (active.Count == 0 || string.IsNullOrWhiteSpace(prompt))
        {
            return null;
        }

        ToolTaskSnapshot? best = null;
        var bestScore = 0;

        foreach (var task in active)
        {
            var score = 0;
            foreach (var token in task.Title.Split([' ', '、', '与', '和', '-', '_'], StringSplitOptions.RemoveEmptyEntries))
            {
                if (token.Length >= 2 && prompt.Contains(token, StringComparison.OrdinalIgnoreCase))
                {
                    score += token.Length;
                }
            }

            if (score > bestScore)
            {
                bestScore = score;
                best = task;
            }
        }

        return best;
    }

    private static bool IsOverdueOrTriageIntent(string prompt) =>
        prompt.Contains("逾期", StringComparison.OrdinalIgnoreCase)
        || prompt.Contains("overdue", StringComparison.OrdinalIgnoreCase)
        || prompt.Contains("整理", StringComparison.OrdinalIgnoreCase)
        || prompt.Contains("triage", StringComparison.OrdinalIgnoreCase)
        || prompt.Contains("优先级", StringComparison.OrdinalIgnoreCase)
        || prompt.Contains("priority", StringComparison.OrdinalIgnoreCase)
        || prompt.Contains("重排", StringComparison.OrdinalIgnoreCase)
        || prompt.Contains("今日", StringComparison.OrdinalIgnoreCase);

    private static bool IsSplitIntent(string prompt) =>
        prompt.Contains("拆", StringComparison.OrdinalIgnoreCase)
        || prompt.Contains("分解", StringComparison.OrdinalIgnoreCase)
        || prompt.Contains("子任务", StringComparison.OrdinalIgnoreCase)
        || prompt.Contains("split", StringComparison.OrdinalIgnoreCase)
        || prompt.Contains("subtask", StringComparison.OrdinalIgnoreCase)
        || prompt.Contains("breakdown", StringComparison.OrdinalIgnoreCase);

    private static bool IsCompleteIntent(string prompt) =>
        prompt.Contains("完成", StringComparison.OrdinalIgnoreCase)
        || prompt.Contains("done", StringComparison.OrdinalIgnoreCase)
        || prompt.Contains("complete", StringComparison.OrdinalIgnoreCase);

    private static List<ToolTaskSnapshot> ParseTasksFromTool(List<LlmMessage> toolMessages, string toolName)
    {
        var results = new List<ToolTaskSnapshot>();
        foreach (var msg in toolMessages.Where(m => string.Equals(m.ToolName, toolName, StringComparison.Ordinal)))
        {
            if (string.IsNullOrWhiteSpace(msg.Content))
            {
                continue;
            }

            try
            {
                using var doc = JsonDocument.Parse(msg.Content);
                if (!doc.RootElement.TryGetProperty("tasks", out var tasksEl) || tasksEl.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var el in tasksEl.EnumerateArray())
                {
                    var id = el.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? string.Empty : string.Empty;
                    var title = el.TryGetProperty("title", out var tEl) ? tEl.GetString() ?? string.Empty : string.Empty;
                    var notes = el.TryGetProperty("notes", out var nEl) ? nEl.GetString() ?? string.Empty : string.Empty;
                    var status = el.TryGetProperty("status", out var sEl) ? sEl.GetString() ?? "Pending" : "Pending";
                    var priority = el.TryGetProperty("priority", out var pEl) ? pEl.GetString() ?? "Medium" : "Medium";
                    var dueDate = el.TryGetProperty("dueDate", out var dEl) && dEl.ValueKind == JsonValueKind.String
                        ? dEl.GetString()
                        : null;
                    var subtaskCount = el.TryGetProperty("subtaskCount", out var scEl) && scEl.TryGetInt32(out var sc)
                        ? sc
                        : 0;

                    if (!string.IsNullOrWhiteSpace(id))
                    {
                        results.Add(new ToolTaskSnapshot(id, title, notes, status, priority, dueDate, subtaskCount));
                    }
                }
            }
            catch (JsonException)
            {
                // Ignore malformed tool payload in demo parser.
            }
        }

        return results;
    }

    private static int EstimateTokens(IReadOnlyList<LlmMessage> messages)
    {
        var chars = messages.Sum(m => (m.Content?.Length ?? 0) + (m.ToolCalls?.Sum(tc => tc.ArgumentsJson.Length + tc.Name.Length) ?? 0));
        return Math.Max(1, (int)Math.Ceiling(chars / 3.5));
    }

    private static int EstimateTextTokens(string text) =>
        Math.Max(1, (int)Math.Ceiling(text.Length / 3.5));

    private sealed record ToolTaskSnapshot(
        string Id,
        string Title,
        string Notes,
        string Status,
        string Priority,
        string? DueDate,
        int SubtaskCount)
    {
        public bool IsActive =>
            string.Equals(Status, "Pending", StringComparison.OrdinalIgnoreCase)
            || string.Equals(Status, "InProgress", StringComparison.OrdinalIgnoreCase);

        public int PriorityRank => Priority switch
        {
            "Urgent" => 3,
            "High" => 2,
            "Medium" => 1,
            _ => 0,
        };
    }
}
