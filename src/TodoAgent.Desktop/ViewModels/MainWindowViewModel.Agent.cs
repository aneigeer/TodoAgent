using System.Text.Json;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.Input;
using TodoAgent.Agent.Orchestration;
using TodoAgent.Domain.Abstractions;
using TodoAgent.Domain.Agent;
using TodoAgent.Domain.Models;
using TodoAgent.Domain.Validation;

namespace TodoAgent.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    [RelayCommand]
    private Task RunSampleOverdueTriageAsync()
    {
        if (!CanStartAssistantAction)
        {
            return Task.CompletedTask;
        }

        IsAgentSelected = true;
        Assistant.AgentPrompt = SamplePromptOverdueTriage;
        return RunAgentPlanAsync();
    }

    [RelayCommand]
    private Task RunSampleSplitComplexTaskAsync()
    {
        if (!CanStartAssistantAction)
        {
            return Task.CompletedTask;
        }

        IsAgentSelected = true;
        Assistant.AgentPrompt = SamplePromptSplitComplex;
        return RunAgentPlanAsync();
    }

    [RelayCommand]
    private Task RunAgentPlanAsync() => RunPlanAsync(null, null);

    [RelayCommand]
    private Task ExtractChecklistAsync(string? selectedText)
    {
        IsAgentSelected = true;
        if (IsMeetingBusy)
        {
            return Task.CompletedTask;
        }

        if (!Assistant.HasPendingPlan)
        {
            Assistant.AssistantSection = "Notes";
        }

        if (TaskWorkspace.SelectedTask is null || Assistant.HasPendingPlan)
        {
            Assistant.AgentErrorMessage = Assistant.HasPendingPlan ? "请先处理下方的提案。" : "请先选择便签。";
            return Task.CompletedTask;
        }

        var source = string.IsNullOrEmpty(selectedText) ? TaskWorkspace.EditNotes : selectedText;
        return RunPlanAsync(TaskWorkspace.SelectedTask.Model, source);
    }

    [RelayCommand]
    private void CancelAgentPlan() => Assistant.CancelCurrentRun();

    [RelayCommand]
    private async Task ExecuteSubTaskAsync(SubTaskItemViewModel? step)
    {
        if (!CanStartAssistantAction || step is null || !TaskWorkspace.EditSubTasks.Contains(step)
            || TaskWorkspace.SelectedTask is not { } selected || selected.Model.IsStepLocked(step.Id))
        {
            return;
        }

        var token = Assistant.BeginNewRunToken();
        TaskWorkspace.RememberExecution(step);
        Assistant.IsAgentRunning = step.IsExecuting = true;
        step.ExecutionError = null;
        StatusMessage = $"正在生成「{step.Title}」的执行结果…";
        try
        {
            var agent = _agentRunnerFactory.Create(_currentSettings);
            step.ExecutionResult = await agent.ExecuteChecklistItemAsync(
                TaskWorkspace.EditTitle, TaskWorkspace.EditNotes, step.Title, token).ConfigureAwait(true);
            StatusMessage = $"「{step.Title}」的结果已显示在清单下方";
            if (selected.Model.SequentialChecklist && !step.IsCompleted)
            {
                await CompleteExecutedStepAsync(selected.Id, step, token).ConfigureAwait(true);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            StatusMessage = "已取消执行";
        }
        catch (Exception ex)
        {
            _logger?.Warning("Checklist execution failed ({ErrorType})", ex.GetType().Name);
            step.ExecutionError = "未能生成结果，请检查 AI 设置和网络后重试。";
            StatusMessage = "清单执行失败";
        }
        finally
        {
            Assistant.IsAgentRunning = step.IsExecuting = false;
        }
    }

    private async Task CompleteExecutedStepAsync(Guid taskId, SubTaskItemViewModel step, CancellationToken token)
    {
        try
        {
            // The user may have switched notes or reopened an earlier step during the request.
            var item = await _repository.GetByIdAsync(taskId, token).ConfigureAwait(true);
            var current = item?.SubTasks.FirstOrDefault(s => s.Id == step.Id);
            if (item is null || !item.SequentialChecklist || current is null || current.Title != step.Title
                || item.IsStepLocked(step.Id) || current.IsCompleted)
            {
                return;
            }

            token.ThrowIfCancellationRequested();
            item.ToggleSubTask(step.Id, _timeProvider.GetUtcNow());
            await SaveChecklistAsync(item).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.Warning(ex, "Failed to save checklist progress");
            step.ExecutionError = "结果已生成，进度保存异常，请刷新后核对。";
        }
    }

    [RelayCommand]
    private void AppendExecution(SubTaskItemViewModel? step)
    {
        if (step?.ExecutionResult is not { } result || step.IsExecuting || !TaskWorkspace.EditSubTasks.Contains(step))
        {
            return;
        }

        var draft = TaskWorkspace.EditNotes;
        var text = $"{step.Title}\n{result}";
        if (!string.IsNullOrEmpty(draft))
        {
            text = $"{draft}\n\n{text}";
        }

        if (text.Length > DomainRules.MaxNotesLength)
        {
            step.ExecutionError = "追加后将超过正文长度限制，请选中需要的部分复制。";
            return;
        }

        TaskWorkspace.EditNotes = text;
        TaskWorkspace.ForgetExecution(step);
        StatusMessage = "已追加到正文草稿，按 Ctrl+S 保存";
    }

    [RelayCommand]
    private void DismissExecution(SubTaskItemViewModel? step)
    {
        if (step is { IsExecuting: false })
        {
            TaskWorkspace.ForgetExecution(step);
        }
    }

    [RelayCommand]
    private void SelectAllProposals() => Assistant.SelectAllProposals();

    [RelayCommand]
    private void DeselectAllProposals() => Assistant.DeselectAllProposals();

    [RelayCommand]
    private async Task ApplySelectedProposalsAsync()
    {
        var prepared = Assistant.PrepareSelectedPlanForApply(
            TaskWorkspace.SelectedTask?.Id,
            TaskWorkspace.EditNotes,
            Team.IsEnterpriseLeader,
            Team.ActiveTeamMember);
        if (prepared is null)
        {
            return;
        }

        var (effectivePlan, selectedIds, delegatedCount, keepDraft) = prepared.Value;
        Assistant.AgentErrorMessage = null;

        try
        {
            var result = await _repository
                .ApplyPlanAsync(effectivePlan, selectedIds, _timeProvider.GetUtcNow())
                .ConfigureAwait(true);

            if (!result.UndoBatch.IsEmpty)
            {
                _undoService.Push(result.UndoBatch);
            }

            Guid? focusId = null;
            if (Assistant.IsDirectPlan && result.UndoBatch.CreatedTaskIds.Count > 0)
            {
                // The repository returns created IDs in the order of the approved Create actions.
                var created = effectivePlan.Actions.First(a => a.Type == ProposedActionType.Create);
                focusId = result.UndoBatch.CreatedTaskIds[0];
                ResetPersonalNoteFilter();
                var today = DomainRules.GetLocalToday(_timeProvider);
                TaskWorkspace.SelectedView = created.DueDate switch
                {
                    null => TodoViewFilter.Inbox,
                    var date when date > today => TodoViewFilter.Future,
                    var date when date < today => TodoViewFilter.Overdue,
                    _ => TodoViewFilter.Today,
                };
                ShowLibrary();
            }

            Assistant.ClearPendingProposal();
            await ReloadTasksAsync(focusId, keepDraft, CancellationToken.None).ConfigureAwait(true);

            var msg = keepDraft
                ? $"已添加 {result.AppliedCount} 条待办"
                : delegatedCount > 0
                    ? $"已下发 {result.AppliedCount} 项团队任务"
                    : $"已应用 AI 提案（{result.AppliedCount} 项变更）";
            ShowUndoToast(msg);
            StatusMessage = Team.IsHostRunning && delegatedCount > 0
                ? $"{msg} · 已实时推送至在线下属端（可按 Ctrl+Z 撤回）"
                : $"{msg} · 可按 Ctrl+Z 一键整批撤回";
        }
        catch (DomainException ex)
        {
            Assistant.AgentErrorMessage = $"应用失败（已自动回滚整个事务）：{ex.Message}";
            StatusMessage = "AI 提案应用失败，数据库已保持原状";
        }
    }

    [RelayCommand]
    private void DismissProposal()
    {
        Assistant.ClearPendingProposal();
        _ = MarkPersistedPendingPlanAsync("dismissed");
        StatusMessage = "已放弃本次 AI 变更提案";
    }

    private async Task RunPlanAsync(TodoItem? note, string? source)
    {
        if (!CanStartAssistantAction)
        {
            return;
        }

        Assistant.AssistantSection = "Notes";
        if (note is null && string.IsNullOrWhiteSpace(Assistant.AgentPrompt))
        {
            Assistant.AgentErrorMessage = "请输入需求，或选择下方的快捷操作。";
            return;
        }

        var snapshot = TaskWorkspace.EditNotes;
        await GenerateProposalAsync(
            (agent, token) => note is null
                ? agent.PlanAsync(Assistant.AgentPrompt, token)
                : agent.PlanNoteAsync(note, source ?? string.Empty, token),
            async (plan, trace) =>
            {
                if (note is null)
                {
                    plan = PrepareDirectPlan(plan);
                    Assistant.SetPendingPlan(plan, isDirectPlan: true);
                    await PersistPendingPlanAsync(plan, trace).ConfigureAwait(true);
                }
                else
                {
                    Assistant.SetPendingPlan(plan, isChecklistPlan: true, checklistTargetId: note.Id,
                        checklistSourceSnapshot: snapshot);
                }

                StatusMessage = note is null
                    ? $"有 {plan.Actions.Count} 项变更待确认"
                    : $"提取到 {plan.Actions.Count} 条待办，请勾选后添加";
            },
            progress: note is null ? "正在分析待办…" : "正在从便签提取待办…",
            failure: "生成提案失败。", errorPrefix: "运行异常", errorStatus: "AI 规划执行出错").ConfigureAwait(true);
    }

    private AgentActionPlan PrepareDirectPlan(AgentActionPlan plan)
    {
        var today = DomainRules.GetLocalToday(_timeProvider);
        return plan with { Actions = plan.Actions.Select(a => a.Type == ProposedActionType.Create
            ? PrepareNewTask(a, today) : a).ToArray() };
    }

    [GeneratedRegex(@"^\s*(?:[-*+•]\s*)?(?:\[\s*\]|☐|□)\s*(.+)$")]
    private static partial Regex UncheckedStep();

    private static ProposedAction PrepareNewTask(ProposedAction action, DateOnly today)
    {
        // Some providers put the checklist in notes even with a structured schema.
        var steps = (action.SubTaskTitles ?? []).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var notes = new List<string>();
        foreach (var line in (action.Notes ?? string.Empty).ReplaceLineEndings("\n").Split('\n'))
        {
            var step = UncheckedStep().Match(line).Groups[1].Value.Trim();
            if (step.Length is 0 or > DomainRules.MaxSubTaskTitleLength || steps.Count >= DomainRules.MaxSubTaskCount)
            {
                notes.Add(line);
                continue;
            }

            if (notes.Count > 0 && notes[^1].Trim().TrimEnd(':', '：') is "清单" or "待办清单")
            {
                notes.RemoveAt(notes.Count - 1);
            }

            if (!steps.Contains(step, StringComparer.OrdinalIgnoreCase))
            {
                steps.Add(step);
            }
        }

        if (steps.Count == 0 && action.Title is { Length: > 0 and <= DomainRules.MaxSubTaskTitleLength } title)
        {
            steps.Add(title);
        }

        return action with
        {
            DueDate = action.ClearDueDate ? null : action.DueDate ?? today,
            SubTaskTitles = steps,
            Notes = string.Join('\n', notes).Trim(),
        };
    }

    private async Task GenerateProposalAsync(
        Func<TaskPlanningAgent, CancellationToken, Task<AgentRunResult>> generate,
        Func<AgentActionPlan, AgentTrace, Task> present,
        string progress, string failure, string errorPrefix, string errorStatus,
        string unchanged = "本次未修改任何任务")
    {
        var token = Assistant.BeginNewRunToken();
        Assistant.IsAgentRunning = true;
        Assistant.ClearPendingProposal();
        StatusMessage = progress;

        try
        {
            var result = await generate(_agentRunnerFactory.Create(_currentSettings), token).ConfigureAwait(true);
            token.ThrowIfCancellationRequested();
            Assistant.PopulateTrace(result.Trace);
            if (!result.Succeeded || result.Plan is null)
            {
                Assistant.AgentErrorMessage = result.ErrorMessage ?? failure;
                StatusMessage = unchanged;
                _logger?.Warning("Agent planning failed: {Error}", Assistant.AgentErrorMessage);
                return;
            }

            await present(result.Plan, result.Trace).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "已取消生成";
        }
        catch (Exception ex)
        {
            _logger?.Error(ex, "Agent request failed: {Operation}", errorStatus);
            Assistant.AgentErrorMessage = $"{errorPrefix}：{ex.Message}";
            StatusMessage = errorStatus;
        }
        finally
        {
            Assistant.IsAgentRunning = false;
        }
    }

    private async Task PersistPendingPlanAsync(AgentActionPlan plan, AgentTrace trace)
    {
        if (_agentRunStore is null)
        {
            return;
        }

        try
        {
            var opts = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            await _agentRunStore.SavePendingAgentRunAsync(
                plan.PlanId,
                JsonSerializer.Serialize(plan, opts),
                JsonSerializer.Serialize(trace, opts),
                _timeProvider.GetUtcNow()).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _logger?.Debug(ex, "Failed to persist pending agent plan");
        }
    }

    private async Task MarkPersistedPendingPlanAsync(string finalStatus)
    {
        if (_agentRunStore is null)
        {
            return;
        }

        try
        {
            await _agentRunStore.MarkPendingAgentRunsAsync(finalStatus, _timeProvider.GetUtcNow()).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _logger?.Debug(ex, "Failed to update persisted pending agent plan status");
        }
    }

    private async Task RestorePersistedPendingPlanAsync(IAgentRunStore runStore, CancellationToken cancellationToken)
    {
        try
        {
            var persisted = await runStore.LoadLatestPendingAgentRunAsync(cancellationToken).ConfigureAwait(true);
            if (persisted is null)
            {
                return;
            }

            var opts = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            var plan = JsonSerializer.Deserialize<AgentActionPlan>(persisted.Value.PlanJson, opts);
            var trace = JsonSerializer.Deserialize<AgentTrace>(persisted.Value.TraceJson, opts);
            if (plan is not null && plan.Actions.Count > 0)
            {
                Assistant.SetPendingPlan(PrepareDirectPlan(plan), isDirectPlan: true);
                if (trace is not null)
                {
                    Assistant.PopulateTrace(trace);
                }

                StatusMessage = $"已恢复上次未确认的 AI 提案（{plan.Actions.Count} 项变更）";
            }
        }
        catch (Exception ex)
        {
            _logger?.Debug(ex, "Failed to restore persisted pending agent plan");
        }
    }
}
