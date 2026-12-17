using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using TodoAgent.Agent.Llm;
using TodoAgent.Agent.Tools;
using TodoAgent.Agent.Validation;
using TodoAgent.Domain.Agent;
using TodoAgent.Domain.Team;
using TodoAgent.Domain.Validation;

namespace TodoAgent.Agent.Orchestration;

/// <summary>
/// Workload-aware and skill-matched team task delegation planner for Leader mode.
/// Reads live member skills &amp; task load via <see cref="TodoReadTools"/>, splits the goal into concrete
/// deliverables, recommends assignees with transparent rationale, and validates every assignee ID via
/// <see cref="ActionPlanValidator"/> before presenting the Diff review card.
/// </summary>
internal static class TeamDelegationPlanner
{
    internal static async Task<AgentRunResult> PlanAsync(
        ILlmClient client,
        TodoReadTools readTools,
        ActionPlanValidator validator,
        TimeProvider timeProvider,
        TaskPlanningAgentOptions options,
        string goalPrompt,
        TeamMember leader,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(leader);

        var totalSw = Stopwatch.StartNew();
        var steps = new List<AgentTraceStep>();
        var stepNumber = 1;
        var retryCount = 0;
        var promptTokens = 0;
        var completionTokens = 0;
        var tokensEstimated = true;
        var activeModel = client.ModelName;

        AgentTrace BuildTrace() => new(
            ModeName: client.ModeName,
            ModelName: activeModel,
            TotalDurationMs: totalSw.ElapsedMilliseconds,
            RetryCount: retryCount,
            EstimatedPromptTokens: promptTokens,
            EstimatedCompletionTokens: completionTokens,
            TokensAreEstimated: tokensEstimated,
            Steps: steps);

        if (string.IsNullOrWhiteSpace(goalPrompt))
        {
            totalSw.Stop();
            return AgentRunResult.Failure("请输入需要拆分并下发的团队目标或项目需求。", BuildTrace());
        }

        if (!leader.IsLeader)
        {
            totalSw.Stop();
            return AgentRunResult.Failure("仅「领导」角色可以执行团队任务拆分与批量下发。", BuildTrace());
        }

        var today = DomainRules.GetLocalToday(timeProvider);

        try
        {
            if (client is DemoLlmClient)
            {
                // Execute real read-only tools so Trace & workload matching reflect live SQLite state.
                var toolSw = Stopwatch.StartNew();
                var workloadResult = await readTools
                    .ExecuteAsync(new LlmToolCall("delegation_call_1", "get_team_workload", "{}"), cancellationToken)
                    .ConfigureAwait(false);
                toolSw.Stop();

                steps.Add(new AgentTraceStep(
                    stepNumber++,
                    AgentTraceStepKind.ToolCall,
                    "get_team_workload",
                    toolSw.ElapsedMilliseconds,
                    "{}",
                    workloadResult.OutputSummary,
                    workloadResult.Succeeded));

                var members = ParseWorkloadSnapshots(workloadResult.JsonPayload);
                if (members.Count == 0)
                {
                    totalSw.Stop();
                    return AgentRunResult.Failure("当前团队还没有配置成员，请先在「团队与联机」中添加下属成员。", BuildTrace());
                }

                var planSw = Stopwatch.StartNew();
                var planJson = BuildDemoDelegationJson(goalPrompt.Trim(), leader, members, today);
                planSw.Stop();

                steps.Add(new AgentTraceStep(
                    stepNumber++,
                    AgentTraceStepKind.LlmCall,
                    "Workload-Aware Delegation (Local)",
                    planSw.ElapsedMilliseconds,
                    $"Goal={goalPrompt.Trim().Length} chars, Members={members.Count}",
                    "Matched skills & balanced active/overdue load across team",
                    Succeeded: true));

                var valSw = Stopwatch.StartNew();
                var validation = await validator.ValidateAsync(planJson, cancellationToken, delegatingLeader: leader)
                    .ConfigureAwait(false);
                valSw.Stop();

                if (!validation.IsValid || validation.Plan is null)
                {
                    steps.Add(new AgentTraceStep(
                        stepNumber++,
                        AgentTraceStepKind.Validation,
                        "ActionPlanValidator",
                        valSw.ElapsedMilliseconds,
                        "Verify assignee IDs & schema",
                        $"Blocked: {string.Join("; ", validation.Errors)}",
                        Succeeded: false));

                    totalSw.Stop();
                    return AgentRunResult.Failure(
                        $"团队派发提案未通过校验：{string.Join(" | ", validation.Errors)}",
                        BuildTrace(),
                        validation.Errors);
                }

                steps.Add(new AgentTraceStep(
                    stepNumber++,
                    AgentTraceStepKind.Validation,
                    "ActionPlanValidator",
                    valSw.ElapsedMilliseconds,
                    "Verify assignee IDs, dates & Create-only gate",
                    $"Passed ({validation.Plan.Actions.Count} delegated task(s))",
                    Succeeded: true));

                totalSw.Stop();
                return AgentRunResult.Success(validation.Plan, BuildTrace());
            }

            // Real LLM mode: tool calling + validator gate + self-repair loop.
            var messages = new List<LlmMessage>
            {
                new(LlmRole.System, BuildSystemPrompt(today, leader)),
                new(LlmRole.User, goalPrompt.Trim()),
            };

            var toolRounds = 0;
            IReadOnlyList<string> lastErrors = [];

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var allowTools = toolRounds < options.MaxToolRounds;

                var llmSw = Stopwatch.StartNew();
                var response = await client
                    .CompleteAsync(
                        new LlmCompletionRequest(messages, allowTools ? readTools.Definitions : [], Temperature: 0.2),
                        cancellationToken)
                    .ConfigureAwait(false);
                llmSw.Stop();

                activeModel = string.IsNullOrWhiteSpace(response.ModelName) ? activeModel : response.ModelName;
                if (response.Usage is not null)
                {
                    promptTokens += response.Usage.PromptTokens;
                    completionTokens += response.Usage.CompletionTokens;
                    tokensEstimated = tokensEstimated && response.Usage.IsEstimated;
                }

                if (response.HasToolCalls && allowTools)
                {
                    toolRounds++;
                    steps.Add(new AgentTraceStep(
                        stepNumber++,
                        AgentTraceStepKind.LlmCall,
                        $"LLM Delegation Tool Round #{toolRounds}",
                        llmSw.ElapsedMilliseconds,
                        $"Messages={messages.Count}",
                        $"Requested {string.Join(", ", response.ToolCalls.Select(c => c.Name))}",
                        Succeeded: true));

                    messages.Add(new LlmMessage(LlmRole.Assistant, response.Content, response.ToolCalls));
                    foreach (var tc in response.ToolCalls)
                    {
                        var tSw = Stopwatch.StartNew();
                        var toolRes = await readTools.ExecuteAsync(tc, cancellationToken).ConfigureAwait(false);
                        tSw.Stop();
                        steps.Add(new AgentTraceStep(
                            stepNumber++,
                            AgentTraceStepKind.ToolCall,
                            tc.Name,
                            tSw.ElapsedMilliseconds,
                            tc.ArgumentsJson,
                            toolRes.OutputSummary,
                            toolRes.Succeeded));
                        messages.Add(new LlmMessage(LlmRole.Tool, toolRes.JsonPayload, ToolCallId: tc.Id, ToolName: tc.Name));
                    }

                    continue;
                }

                steps.Add(new AgentTraceStep(
                    stepNumber++,
                    AgentTraceStepKind.LlmCall,
                    retryCount == 0 ? "LLM Delegation Plan" : $"LLM Repair Attempt #{retryCount}",
                    llmSw.ElapsedMilliseconds,
                    $"Messages={messages.Count}",
                    $"Received {(response.Content?.Length ?? 0)} chars",
                    Succeeded: !string.IsNullOrWhiteSpace(response.Content)));

                var valSw = Stopwatch.StartNew();
                var validation = await validator
                    .ValidateAsync(response.Content, cancellationToken, delegatingLeader: leader)
                    .ConfigureAwait(false);
                valSw.Stop();

                var guardErrors = new List<string>(validation.Errors);
                if (validation.IsValid && validation.Plan is not null)
                {
                    if (validation.Plan.Actions.Any(a => a.Type != ProposedActionType.Create && a.Type != ProposedActionType.Update))
                    {
                        guardErrors.Add("Team delegation plans may only Create or Update tasks.");
                    }
                }

                if (validation.IsValid && validation.Plan is not null && guardErrors.Count == 0)
                {
                    steps.Add(new AgentTraceStep(
                        stepNumber++,
                        AgentTraceStepKind.Validation,
                        "ActionPlanValidator",
                        valSw.ElapsedMilliseconds,
                        "Verify assignee IDs & schema",
                        $"Passed ({validation.Plan.Actions.Count} delegated task(s))",
                        Succeeded: true));

                    totalSw.Stop();
                    return AgentRunResult.Success(validation.Plan, BuildTrace());
                }

                lastErrors = guardErrors;
                steps.Add(new AgentTraceStep(
                    stepNumber++,
                    AgentTraceStepKind.Validation,
                    "ActionPlanValidator",
                    valSw.ElapsedMilliseconds,
                    "Verify assignee IDs & schema",
                    $"Blocked ({guardErrors.Count}): {string.Join("; ", guardErrors)}",
                    Succeeded: false));

                if (retryCount >= options.MaxValidationRetries)
                {
                    totalSw.Stop();
                    return AgentRunResult.Failure(
                        $"团队派发提案未通过校验门禁：{string.Join(" | ", lastErrors)}",
                        BuildTrace(),
                        lastErrors);
                }

                retryCount++;
                steps.Add(new AgentTraceStep(
                    stepNumber++,
                    AgentTraceStepKind.Retry,
                    $"Retry #{retryCount}",
                    0,
                    $"Feeding {guardErrors.Count} error(s) back to LLM",
                    "Requesting repaired delegation JSON",
                    Succeeded: true));

                messages.Add(new LlmMessage(LlmRole.Assistant, response.Content ?? string.Empty));
                messages.Add(new LlmMessage(
                    LlmRole.User,
                    "Your delegation JSON failed validation:\n- "
                    + string.Join("\n- ", guardErrors)
                    + "\nUse real member IDs from get_team_workload and return ONLY valid JSON."));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            totalSw.Stop();
            steps.Add(new AgentTraceStep(stepNumber, AgentTraceStepKind.Error, "Cancelled", 0, "User cancelled", "Stopped", false));
            return AgentRunResult.Failure("已取消团队任务拆分。", BuildTrace());
        }
        catch (Exception ex) when (ex is TimeoutException or HttpRequestException or InvalidOperationException)
        {
            totalSw.Stop();
            steps.Add(new AgentTraceStep(stepNumber, AgentTraceStepKind.Error, ex.GetType().Name, 0, "Runtime error", ex.Message, false));
            return AgentRunResult.Failure($"团队任务拆分失败：{ex.Message}", BuildTrace());
        }
    }

    private static string BuildDemoDelegationJson(
        string goalPrompt,
        TeamMember leader,
        List<MemberWorkloadSnapshot> allMembers,
        DateOnly today)
    {
        var subordinates = allMembers.Where(m => !m.IsLeader).ToList();
        var candidates = subordinates.Count > 0 ? subordinates : allMembers;
        var assignedInBatch = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        var deliverables = ExtractDeliverablesFromGoal(goalPrompt, today);
        var actions = new JsonArray();

        foreach (var item in deliverables)
        {
            var (chosen, matchedSkill) = PickBestMember(item.Title + " " + item.Notes + " " + string.Join(' ', item.Hints), candidates, assignedInBatch);
            assignedInBatch[chosen.Id] = assignedInBatch.GetValueOrDefault(chosen.Id) + 1;

            var skillNote = string.IsNullOrWhiteSpace(matchedSkill)
                ? $"当前负载最低（活跃 {chosen.ActiveCount} / 逾期 {chosen.OverdueCount}）"
                : $"匹配技能「{matchedSkill}」，当前活跃 {chosen.ActiveCount} 项（逾期 {chosen.OverdueCount} 项）";

            var actionObj = new JsonObject
            {
                ["type"] = "Create",
                ["title"] = item.Title,
                ["notes"] = item.Notes,
                ["priority"] = item.Priority,
                ["dueDate"] = item.DueDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ["tags"] = new JsonArray("delegated", item.Tag),
                ["assigneeId"] = chosen.Id,
                ["assigneeName"] = chosen.Name,
                ["rationale"] = $"推荐指派给 {chosen.Name}：{skillNote}。",
            };

            if (item.SubTasks.Length > 0)
            {
                var subs = new JsonArray();
                foreach (var s in item.SubTasks)
                {
                    subs.Add(s);
                }

                actionObj["subTaskTitles"] = subs;
            }

            actions.Add(actionObj);
        }

        var plan = new JsonObject
        {
            ["summary"] = $"已由 {leader.Name} 将目标拆解为 {actions.Count} 项可执行任务，并结合技能标签与当前负载推荐指派人（确认前可在卡片内微调）。",
            ["actions"] = actions,
        };

        return plan.ToJsonString();
    }

    private static List<DelegatedDeliverable> ExtractDeliverablesFromGoal(string goalPrompt, DateOnly today)
    {
        // If user explicitly listed multiple bullet/comma/newline items, split them faithfully.
        var explicitParts = goalPrompt
            .Split(['\r', '\n', '；', ';'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Where(p => p.Length >= 4)
            .ToList();

        if (explicitParts.Count >= 2)
        {
            return explicitParts.Take(6).Select((part, idx) => new DelegatedDeliverable(
                Title: part.Length > 72 ? part[..72].Trim() + "…" : part,
                Notes: $"由领导拆分下发自目标：{goalPrompt}",
                Priority: idx == 0 ? "High" : "Medium",
                DueDate: today.AddDays(idx + 1),
                Tag: "sprint",
                Hints: [part],
                SubTasks: [])).ToList();
        }

        // Standard project milestone breakdown covering Frontend/UI, Backend/Data, AI/Testing.
        var shortGoal = goalPrompt.Length > 36 ? goalPrompt[..36].Trim() + "…" : goalPrompt;
        return
        [
            new DelegatedDeliverable(
                Title: $"前端界面与交互走查：{shortGoal}",
                Notes: $"围绕目标「{goalPrompt}」完成 Avalonia UI 布局、深浅色适配与细节打磨。",
                Priority: "High",
                DueDate: today.AddDays(1),
                Tag: "ui",
                Hints: ["Avalonia", "UI", "前端", "设计", "文档"],
                SubTasks: ["核对高/低分辨率排版与交互状态", "补充界面说明与视觉截图"]),
            new DelegatedDeliverable(
                Title: $"数据存储与核心接口实现：{shortGoal}",
                Notes: $"围绕目标「{goalPrompt}」完成 SQLite 持久化、查询性能与异常事务回滚保障。",
                Priority: "Urgent",
                DueDate: today.AddDays(1),
                Tag: "backend",
                Hints: ["SQLite", "后端", "性能", "C#", "数据库"],
                SubTasks: ["实现主干存储逻辑与索引优化", "验证并发与事务失败回滚"]),
            new DelegatedDeliverable(
                Title: $"AI 编排验证与端到端测试：{shortGoal}",
                Notes: $"围绕目标「{goalPrompt}」完善 Agent 门禁规则、边界用例与全量回归测试。",
                Priority: "High",
                DueDate: today.AddDays(2),
                Tag: "agent",
                Hints: ["Agent", "AI", "Whisper", "MCP", "测试"],
                SubTasks: ["补充异常/幻觉拦截单测", "执行 Release -warnaserror 全量测试验收"]),
        ];
    }

    private static (MemberWorkloadSnapshot Chosen, string? MatchedSkill) PickBestMember(
        string text,
        List<MemberWorkloadSnapshot> candidates,
        Dictionary<string, int> assignedInBatch)
    {
        var best = candidates[0];
        string? bestSkill = null;
        var bestScore = int.MinValue;

        foreach (var member in candidates)
        {
            var score = 0;
            string? matchedSkill = null;

            // Explicit member name mention has highest priority.
            if (text.Contains(member.Name, StringComparison.OrdinalIgnoreCase))
            {
                score += 50;
                matchedSkill = "指定姓名";
            }

            foreach (var skill in member.Skills)
            {
                if (skill.Length >= 2 && text.Contains(skill, StringComparison.OrdinalIgnoreCase))
                {
                    score += 12;
                    matchedSkill ??= skill;
                }
            }

            var batchCount = assignedInBatch.GetValueOrDefault(member.Id);
            score -= (member.LoadScore * 3) + (batchCount * 5);

            if (score > bestScore)
            {
                bestScore = score;
                best = member;
                bestSkill = matchedSkill;
            }
        }

        return (best, bestSkill);
    }

    private static List<MemberWorkloadSnapshot> ParseWorkloadSnapshots(string json)
    {
        var list = new List<MemberWorkloadSnapshot>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("members", out var membersEl) || membersEl.ValueKind != JsonValueKind.Array)
            {
                return list;
            }

            foreach (var el in membersEl.EnumerateArray())
            {
                var id = el.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? string.Empty : string.Empty;
                var name = el.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? string.Empty : string.Empty;
                var role = el.TryGetProperty("role", out var roleEl) ? roleEl.GetString() ?? "Member" : "Member";
                var active = el.TryGetProperty("activeCount", out var aEl) && aEl.TryGetInt32(out var a) ? a : 0;
                var overdue = el.TryGetProperty("overdueCount", out var oEl) && oEl.TryGetInt32(out var o) ? o : 0;
                var load = el.TryGetProperty("loadScore", out var lEl) && lEl.TryGetInt32(out var l) ? l : active + (overdue * 2);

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

                if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(name))
                {
                    list.Add(new MemberWorkloadSnapshot(
                        id,
                        name,
                        string.Equals(role, "Leader", StringComparison.OrdinalIgnoreCase),
                        skills,
                        active,
                        overdue,
                        load));
                }
            }
        }
        catch (JsonException)
        {
            // Ignore malformed snapshot.
        }

        return list;
    }

    private static string BuildSystemPrompt(DateOnly today, TeamMember leader)
    {
        var todayIso = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return $$"""
            You are TodoAgent's Team Delegation Planner acting for Leader "{{leader.Name}}".
            Today's local date is {{todayIso}}.

            Rules:
            1. ALWAYS call `get_team_workload` first to inspect active team members, their skills, and their current task load.
            2. Split the Leader's goal into 2–6 clear, actionable deliverables and assign each task to the best-fitting team member based on BOTH skill match and balanced workload.
            3. Every `assigneeId` MUST come verbatim from `get_team_workload`. Never invent member IDs.
            4. Return ONLY a strict JSON object with Create actions:
            {
              "summary": "Brief summary of the split and assignment strategy",
              "actions": [
                {
                  "type": "Create",
                  "title": "Actionable task title",
                  "notes": "Acceptance criteria and context",
                  "priority": "Low | Medium | High | Urgent",
                  "dueDate": "YYYY-MM-DD",
                  "tags": ["delegated"],
                  "subTaskTitles": ["Optional step 1", "Optional step 2"],
                  "assigneeId": "GUID from get_team_workload",
                  "assigneeName": "Member name",
                  "rationale": "Why this member was chosen (skills + current load)"
                }
              ]
            }
            """;
    }

    private sealed record MemberWorkloadSnapshot(
        string Id,
        string Name,
        bool IsLeader,
        List<string> Skills,
        int ActiveCount,
        int OverdueCount,
        int LoadScore);

    private sealed record DelegatedDeliverable(
        string Title,
        string Notes,
        string Priority,
        DateOnly DueDate,
        string Tag,
        string[] Hints,
        string[] SubTasks);
}
