using System.Text.Json;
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

            Assistant.ClearPendingProposal();
            await ReloadTasksAsync(null, keepDraft, CancellationToken.None).ConfigureAwait(true);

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
                Assistant.SetPendingPlan(plan, isChecklistPlan: note is not null, checklistTargetId: note?.Id,
                    checklistSourceSnapshot: note is null ? null : snapshot);
                if (note is null)
                {
                    await PersistPendingPlanAsync(plan, trace).ConfigureAwait(true);
                }

                StatusMessage = note is null
                    ? $"有 {plan.Actions.Count} 项变更待确认"
                    : $"提取到 {plan.Actions.Count} 条待办，请勾选后添加";
            },
            progress: note is null ? "正在分析待办…" : "正在从便签提取待办…",
            failure: "生成提案失败。", errorPrefix: "运行异常", errorStatus: "AI 规划执行出错").ConfigureAwait(true);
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
                Assistant.SetPendingPlan(plan);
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
