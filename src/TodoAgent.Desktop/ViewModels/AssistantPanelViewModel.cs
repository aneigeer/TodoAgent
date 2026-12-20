using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using TodoAgent.Agent.Orchestration;
using TodoAgent.Domain.Agent;
using TodoAgent.Domain.Models;
using TodoAgent.Domain.Team;

namespace TodoAgent.Desktop.ViewModels;

/// <summary>
/// Manages AI assistant prompt state, active plan/Diff proposals, checklist extraction state,
/// execution trace telemetry, and cancellation lifecycle.
/// </summary>
public sealed partial class AssistantPanelViewModel : ObservableObject, IDisposable
{
    private AgentActionPlan? _pendingPlan;
    private CancellationTokenSource? _agentCts;
    private Guid? _checklistTarget;
    private string? _checklistSource;

    [ObservableProperty]
    private string _agentPrompt = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanApplyProposal))]
    private bool _isAgentRunning;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotesSection))]
    [NotifyPropertyChangedFor(nameof(IsMeetingSection))]
    [NotifyPropertyChangedFor(nameof(IsTeamSection))]
    private string _assistantSection = "Notes";

    [ObservableProperty]
    private string? _agentErrorMessage;

    [ObservableProperty]
    private string _currentPlanSummary = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanApplyProposal))]
    [NotifyPropertyChangedFor(nameof(ApplyProposalButtonText))]
    private bool _hasPendingPlan;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanApplyProposal))]
    [NotifyPropertyChangedFor(nameof(ApplyProposalButtonText))]
    private int _selectedProposalCount;

    [ObservableProperty]
    private bool _hasTrace;

    [ObservableProperty]
    private string _traceSummaryLine = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ApplyProposalButtonText))]
    private bool _isChecklistPlan;

    public ObservableCollection<ProposedActionItemViewModel> ProposedActions { get; } = [];

    public ObservableCollection<TraceStepViewModel> TraceSteps { get; } = [];

    public bool IsNotesSection => AssistantSection == "Notes";

    public bool IsMeetingSection => AssistantSection == "Meeting";

    public bool IsTeamSection => AssistantSection == "Team";

    public bool CanApplyProposal => HasPendingPlan && SelectedProposalCount > 0 && !IsAgentRunning;

    public string ApplyProposalButtonText => IsChecklistPlan
        ? $"添加到清单 ({SelectedProposalCount})"
        : $"确认应用 ({SelectedProposalCount})";

    public AgentActionPlan? PendingPlan => _pendingPlan;

    public bool IsDirectPlan { get; private set; }

    public bool IsCurrentRunCancelled => _agentCts?.IsCancellationRequested == true;

    public CancellationToken BeginNewRunToken()
    {
        _agentCts?.Cancel();
        _agentCts?.Dispose();
        _agentCts = new CancellationTokenSource();
        return _agentCts.Token;
    }

    public void CancelCurrentRun()
    {
        _agentCts?.Cancel();
    }

    public void PopulateTrace(AgentTrace trace)
    {
        ArgumentNullException.ThrowIfNull(trace);
        TraceSteps.Clear();
        foreach (var step in trace.Steps)
        {
            TraceSteps.Add(new TraceStepViewModel(step));
        }

        var tokenPrefix = trace.TokensAreEstimated ? "~" : string.Empty;
        TraceSummaryLine =
            $"{trace.ModeName} · {trace.ModelName} · {trace.TotalDurationMs} ms · 重试 {trace.RetryCount} 次 · Tokens {tokenPrefix}{trace.EstimatedPromptTokens + trace.EstimatedCompletionTokens}";
        HasTrace = true;
    }

    public void SetPendingPlan(
        AgentActionPlan plan,
        bool isChecklistPlan = false,
        Guid? checklistTargetId = null,
        string? checklistSourceSnapshot = null,
        IReadOnlyList<AssigneeOptionViewModel>? assigneeOptions = null,
        bool isDirectPlan = false)
    {
        ArgumentNullException.ThrowIfNull(plan);
        _checklistTarget = checklistTargetId;
        _checklistSource = checklistSourceSnapshot;
        IsChecklistPlan = isChecklistPlan;
        IsDirectPlan = isDirectPlan;
        _pendingPlan = plan;
        CurrentPlanSummary = plan.Summary;

        ProposedActions.Clear();
        foreach (var action in plan.Actions)
        {
            ProposedActions.Add(new ProposedActionItemViewModel(
                action,
                RecalculateProposalSelection,
                isChecklistPlan,
                assigneeOptions));
        }

        HasPendingPlan = true;
        RecalculateProposalSelection();
    }

    public void ClearPendingProposal()
    {
        _pendingPlan = null;
        IsChecklistPlan = false;
        IsDirectPlan = false;
        _checklistSource = null;
        _checklistTarget = null;
        AgentErrorMessage = null;
        CurrentPlanSummary = string.Empty;
        ProposedActions.Clear();
        HasPendingPlan = false;
        SelectedProposalCount = 0;
    }

    public void SelectAllProposals()
    {
        foreach (var item in ProposedActions)
        {
            item.IsSelected = true;
        }
    }

    public void DeselectAllProposals()
    {
        foreach (var item in ProposedActions)
        {
            item.IsSelected = false;
        }
    }

    public (AgentActionPlan EffectivePlan, HashSet<Guid> SelectedIds, int DelegatedCount, bool KeepDraft)?
        PrepareSelectedPlanForApply(
            Guid? selectedTaskId,
            string currentEditNotes,
            bool isEnterpriseLeader,
            TeamMember? activeTeamMember)
    {
        if (_pendingPlan is null)
        {
            return null;
        }

        if (IsChecklistPlan && (selectedTaskId != _checklistTarget || currentEditNotes != _checklistSource))
        {
            AgentErrorMessage = "便签或正文已变化，请返回原便签，或放弃后重新提取。";
            return null;
        }

        var selectedItems = ProposedActions.Where(p => p.IsSelected).ToList();
        if (selectedItems.Count == 0)
        {
            AgentErrorMessage = "请至少勾选 1 项变更再应用。";
            return null;
        }

        var effectiveActions = selectedItems
            .Select(item =>
            {
                var action = item.BuildEffectiveAction();
                if (isEnterpriseLeader && action.AssigneeId is not null && action.AssignedById is null)
                {
                    action = action with
                    {
                        AssignedById = activeTeamMember?.Id,
                        AssignedByNameSnapshot = activeTeamMember?.Name,
                    };
                }

                return action;
            })
            .ToList();

        var effectivePlan = _pendingPlan with { Actions = effectiveActions };
        var selectedIds = effectiveActions.Select(a => a.ActionId).ToHashSet();
        var delegatedCount = effectiveActions.Count(a => a.AssigneeId is not null);
        return (effectivePlan, selectedIds, delegatedCount, IsChecklistPlan);
    }

    public void RecalculateProposalSelection()
    {
        SelectedProposalCount = ProposedActions.Count(p => p.IsSelected);
    }

    public void Dispose()
    {
        _agentCts?.Cancel();
        _agentCts?.Dispose();
    }
}
