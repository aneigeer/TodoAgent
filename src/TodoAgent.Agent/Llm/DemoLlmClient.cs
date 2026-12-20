using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using TodoAgent.Agent.Orchestration;
using TodoAgent.Domain.Team;
using TodoAgent.Domain.Validation;

namespace TodoAgent.Agent.Llm;

/// <summary>
/// Deterministic, zero-API-key local planning engine that participates in multi-turn tool calling
/// and produces grounded ActionPlans referencing live SQLite tasks.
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

        var systemPrompt = request.Messages.FirstOrDefault(m => m.Role == LlmRole.System)?.Content ?? string.Empty;
        var userPrompt = request.Messages.FirstOrDefault(m => m.Role == LlmRole.User)?.Content ?? string.Empty;
        var toolMessages = request.Messages.Where(m => m.Role == LlmRole.Tool).ToList();
        var promptEstimate = TokenEstimator.EstimateMessages(request.Messages);
        var today = DomainRules.GetLocalToday(_timeProvider);

        if (systemPrompt.StartsWith("You are TodoAgent's checklist assistant.", StringComparison.Ordinal))
        {
            using var input = JsonDocument.Parse(userPrompt);
            var step = input.RootElement.GetProperty("step").GetString()!;
            var draft = step.Contains("面试", StringComparison.Ordinal)
                ? "自我介绍草稿\n您好，我是[姓名]，应聘[岗位]。在[项目]中，我负责[职责]，通过[具体做法]实现了[可量化成果]。这段经历能帮助我解决贵团队的[业务问题]。\n\n反问面试官\n入职前三个月，您最希望我独立解决哪个问题？"
                : $"「{step}」执行提纲\n1. 明确交付物和验收标准，列出还缺的材料。\n2. 先完成可供检查的初稿，标明需要确认的细节。\n3. 逐项核对后交付，记录反馈与下一步。";
            return TextResult($"本地演示 · {step}\n\n{draft}", promptEstimate);
        }

        // Mode 1: Note checklist extraction.
        if (systemPrompt.Contains("""{"items":["step"]}""", StringComparison.Ordinal))
        {
            var items = NoteChecklistPlanner.ExtractLines(userPrompt).ToArray();
            return TextResult(JsonSerializer.Serialize(new { items }), promptEstimate);
        }

        // Mode 2: Meeting transcript extraction.
        if (userPrompt.Contains("<meeting_transcript>", StringComparison.Ordinal))
        {
            var transcript = ExtractXmlTag(userPrompt, "meeting_transcript") ?? userPrompt;
            var teamMembers = ParseTeamMembersFromSystemPrompt(systemPrompt);
            return TextResult(MeetingTranscriptPlanner.BuildDemoPlanJson(transcript.Trim(), today, teamMembers), promptEstimate);
        }

        // Mode 3: Team delegation via multi-turn tool calling.
        if (systemPrompt.Contains("Team Delegation Planner", StringComparison.Ordinal))
        {
            if (toolMessages.Count == 0)
            {
                return ToolCallsResult([new LlmToolCall("demo_delegation_1", "get_team_workload", "{}")], promptEstimate);
            }

            var workloadPayload = toolMessages.LastOrDefault(m => m.ToolName == "get_team_workload")?.Content ?? "{}";
            var members = TeamDelegationPlanner.ParseWorkloadSnapshots(workloadPayload);
            var leaderName = ExtractLeaderNameFromSystemPrompt(systemPrompt);
            var delegationJson = members.Count == 0
                ? """{"summary":"当前团队还没有配置成员。","actions":[]}"""
                : TeamDelegationPlanner.BuildDemoDelegationJson(userPrompt.Trim(), leaderName, members, today);
            return TextResult(delegationJson, promptEstimate);
        }

        // Mode 4: Standard task planning.
        if (toolMessages.Count == 0)
        {
            return ToolCallsResult(BuildInitialToolCalls(userPrompt), promptEstimate);
        }

        var overdueTasks = ParseTasksFromTool(toolMessages, "list_overdue_tasks");
        var allTasks = ParseTasksFromTool(toolMessages, "search_tasks");
        return TextResult(BuildGroundedPlanJson(userPrompt, today, overdueTasks, allTasks), promptEstimate);
    }

    private Task<LlmCompletionResponse> TextResult(string content, int promptEstimate) =>
        Task.FromResult(new LlmCompletionResponse(
            Content: content,
            ToolCalls: [],
            ModelName: ModelName,
            Usage: new LlmUsage(promptEstimate, Math.Max(1, TokenEstimator.EstimateText(content)), IsEstimated: true),
            FinishReason: "stop"));

    private Task<LlmCompletionResponse> ToolCallsResult(List<LlmToolCall> calls, int promptEstimate) =>
        Task.FromResult(new LlmCompletionResponse(
            Content: null,
            ToolCalls: calls,
            ModelName: ModelName,
            Usage: new LlmUsage(promptEstimate, Math.Max(1, calls.Sum(c => TokenEstimator.EstimateText(c.Name + c.ArgumentsJson))), IsEstimated: true),
            FinishReason: "tool_calls"));

    private static string? ExtractXmlTag(string text, string tagName)
    {
        var startTag = $"<{tagName}>";
        var start = text.IndexOf(startTag, StringComparison.Ordinal);
        var end = text.IndexOf($"</{tagName}>", StringComparison.Ordinal);
        return start >= 0 && end > start ? text[(start + startTag.Length)..end] : null;
    }

    private static string ExtractLeaderNameFromSystemPrompt(string systemPrompt)
    {
        const string marker = "acting for Leader \"";
        var start = systemPrompt.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0)
        {
            return "领导";
        }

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
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return list;
            }

            foreach (var el in doc.RootElement.EnumerateArray())
            {
                if (!el.TryGetProperty("id", out var idEl) || !Guid.TryParse(idEl.GetString(), out var id))
                {
                    continue;
                }

                var name = ReadStr(el, "name");
                if (string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                var role = Enum.TryParse<TeamRole>(ReadStr(el, "role"), ignoreCase: true, out var parsed)
                    ? parsed
                    : TeamRole.Member;
                var skills = el.TryGetProperty("skills", out var sEl) && sEl.ValueKind == JsonValueKind.Array
                    ? sEl.EnumerateArray()
                        .Where(s => s.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(s.GetString()))
                        .Select(s => s.GetString()!)
                        .ToList()
                    : [];

                list.Add(TeamMember.Rehydrate(id, name, role, skills, isActive: true, DateTimeOffset.UtcNow));
            }
        }
        catch (JsonException)
        {
            // Ignore malformed context block.
        }

        return list;
    }

    private static List<LlmToolCall> BuildInitialToolCalls(string userPrompt) =>
        IsSplitIntent(userPrompt)
            ? [
                new LlmToolCall("demo_call_1", "get_workload_summary", "{}"),
                new LlmToolCall("demo_call_2", "search_tasks", """{"query":"","include_archived":false,"limit":30}"""),
            ]
            : [
                new LlmToolCall("demo_call_1", "get_workload_summary", "{}"),
                new LlmToolCall("demo_call_2", "list_overdue_tasks", """{"limit":20}"""),
                new LlmToolCall("demo_call_3", "search_tasks", """{"query":"","include_archived":false,"limit":30}"""),
            ];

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

        if (IsCompleteIntent(userPrompt) && FindBestMatchingActiveTask(userPrompt, allTasks) is { } matched)
        {
            return new JsonObject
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
            }.ToJsonString();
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
                actions.Add(new JsonObject
                {
                    ["type"] = "Update",
                    ["targetTaskId"] = task.Id,
                    ["priority"] = i == 0 ? "Urgent" : (task.PriorityRank < 2 ? "High" : task.Priority),
                    ["dueDate"] = FormatIsoDate(targetDate),
                    ["rationale"] = i == 0
                        ? $"已逾期（原截止 {task.DueDate}），提升为 Urgent 并排入今日优先完成。"
                        : $"已逾期（原截止 {task.DueDate}），错峰重排到明日并拉高关注度，避免今日过载。",
                });
            }

            var hasReview = allTasks.Any(t => t.IsActive && ContainsAny(t.Title, "复盘", "review"));
            if (!hasReview && actions.Count < 5)
            {
                actions.Add(new JsonObject
                {
                    ["type"] = "Create",
                    ["title"] = "晚间 15 分钟进度回顾与明日排期",
                    ["notes"] = "检查今日重排的逾期任务完成度，确认明日阻塞项。",
                    ["priority"] = "Medium",
                    ["dueDate"] = FormatIsoDate(today),
                    ["tags"] = new JsonArray("review", "planning"),
                    ["rationale"] = "补充轻量化日终检查点，防止任务再次滚雪球逾期。",
                });
            }

            return new JsonObject
            {
                ["summary"] = $"检测到 {overdueTasks.Count} 条逾期任务，建议分批重排截止日期并聚焦今日最高优先级事项。",
                ["actions"] = actions,
            }.ToJsonString();
        }

        var topActive = allTasks.Where(t => t.IsActive).OrderByDescending(t => t.PriorityRank).FirstOrDefault();
        actions.Add(topActive is not null
            ? new JsonObject
            {
                ["type"] = "Update",
                ["targetTaskId"] = topActive.Id,
                ["priority"] = "Urgent",
                ["dueDate"] = FormatIsoDate(today),
                ["rationale"] = "当前无逾期积压，建议聚焦此核心任务并将其锁定为今日首要交付。",
            }
            : new JsonObject
            {
                ["type"] = "Create",
                ["title"] = "规划本周三个核心交付目标",
                ["priority"] = "High",
                ["dueDate"] = FormatIsoDate(today),
                ["tags"] = new JsonArray("planning"),
                ["rationale"] = "当前待办列表为空，建议先确立本周最关键的 3 项结果。",
            });

        return new JsonObject
        {
            ["summary"] = "当前没有逾期任务，已为你梳理今日最值得投入的核心任务。",
            ["actions"] = actions,
        }.ToJsonString();
    }

    private static string BuildSplitSubtasksPlan(string userPrompt, DateOnly today, List<ToolTaskSnapshot> allTasks)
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
            actions.Add(new JsonObject
            {
                ["type"] = "SplitSubtasks",
                ["targetTaskId"] = target.Id,
                ["subTaskTitles"] = new JsonArray(subtasks.Select(s => (JsonNode?)s).ToArray()),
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
                    updateAction["dueDate"] = FormatIsoDate(today.AddDays(3));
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
            ["dueDate"] = FormatIsoDate(today.AddDays(2)),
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

        var priority = ContainsAny(cleaned, "紧急", "urgent")
            ? "Urgent"
            : ContainsAny(cleaned, "重要", "high") ? "High" : "Medium";
        var dueDate = MeetingTranscriptPlanner.InferDueDate(userPrompt, today) ?? today;
        var steps = userPrompt.Contains("面试", StringComparison.Ordinal)
            ? new JsonArray("准备面试自我介绍", "练习面试常见问题", "准备向面试官提问")
            : new JsonArray(cleaned);

        return new JsonObject
        {
            ["summary"] = $"已将你的想法整理为结构化待办任务（优先级 {priority}，目标日期 {dueDate:yyyy-MM-dd}）。",
            ["actions"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "Create",
                    ["title"] = cleaned,
                    ["subTaskTitles"] = steps,
                    ["notes"] = "由 TodoAgent Demo 本地规划引擎自动整理，确认前可自由勾选或修改。",
                    ["priority"] = priority,
                    ["dueDate"] = FormatIsoDate(dueDate),
                    ["tags"] = new JsonArray("ai-planned"),
                    ["rationale"] = "把自然语言指令转为包含优先级与截止日期的可执行任务。",
                },
            },
        }.ToJsonString();
    }

    private static string[] GenerateSubtasksForTask(ToolTaskSnapshot task)
    {
        var combined = $"{task.Title} {task.Notes}";
        if (ContainsAny(combined, "MCP", "Agent"))
        {
            return
            [
                "梳理只读 Tools 与写操作的权限隔离清单",
                "定义 MCP Server Resource / Tool Schema 草案",
                "设计上下文压缩与长任务 Trace 采样策略",
                "准备 5 条离线评测用例验证门禁拦截率",
            ];
        }

        if (ContainsAny(combined, "周报", "复盘"))
        {
            return
            [
                "汇总本周已完成任务与核心指标",
                "提炼 2 个关键阻塞点与应对方案",
                "确认下周 Top 3 优先级目标并发送",
            ];
        }

        if (ContainsAny(combined, "文档", "架构", "Avalonia"))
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
        if (string.IsNullOrWhiteSpace(prompt))
        {
            return null;
        }

        ToolTaskSnapshot? best = null;
        var bestScore = 0;
        foreach (var task in tasks.Where(t => t.IsActive))
        {
            var score = task.Title
                .Split([' ', '、', '与', '和', '-', '_'], StringSplitOptions.RemoveEmptyEntries)
                .Where(token => token.Length >= 2 && prompt.Contains(token, StringComparison.OrdinalIgnoreCase))
                .Sum(token => token.Length);
            if (score > bestScore)
            {
                bestScore = score;
                best = task;
            }
        }

        return best;
    }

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
                    var id = ReadStr(el, "id");
                    if (string.IsNullOrWhiteSpace(id))
                    {
                        continue;
                    }

                    var dueDate = el.TryGetProperty("dueDate", out var dEl) && dEl.ValueKind == JsonValueKind.String ? dEl.GetString() : null;
                    var subtaskCount = el.TryGetProperty("subtaskCount", out var scEl) && scEl.TryGetInt32(out var sc) ? sc : 0;
                    results.Add(new ToolTaskSnapshot(
                        id, ReadStr(el, "title"), ReadStr(el, "notes"),
                        ReadStr(el, "status", "Pending"), ReadStr(el, "priority", "Medium"),
                        dueDate, subtaskCount));
                }
            }
            catch (JsonException)
            {
                // Ignore malformed tool payload.
            }
        }

        return results;
    }

    private static bool IsOverdueOrTriageIntent(string prompt) =>
        ContainsAny(prompt, "逾期", "overdue", "整理", "triage", "优先级", "priority", "重排", "今日");

    private static bool IsSplitIntent(string prompt) =>
        ContainsAny(prompt, "拆", "分解", "子任务", "split", "subtask", "breakdown");

    private static bool IsCompleteIntent(string prompt) =>
        ContainsAny(prompt, "完成", "done", "complete");

    private static bool ContainsAny(string text, params string[] keywords) =>
        keywords.Any(k => text.Contains(k, StringComparison.OrdinalIgnoreCase));

    private static string ReadStr(JsonElement el, string prop, string fallback = "") =>
        el.TryGetProperty(prop, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? fallback : fallback;

    private static string FormatIsoDate(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private sealed record ToolTaskSnapshot(
        string Id, string Title, string Notes, string Status, string Priority, string? DueDate, int SubtaskCount)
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
