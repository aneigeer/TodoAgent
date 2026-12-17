using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using TodoAgent.Domain.Agent;
using TodoAgent.Domain.Models;

namespace TodoAgent.Desktop.ViewModels;

public sealed partial class ProposedActionItemViewModel : ObservableObject
{
    private readonly Action _onSelectionChanged;

    [ObservableProperty]
    private bool _isSelected = true;

    [ObservableProperty]
    private AssigneeOptionViewModel? _selectedAssignee;

    public ProposedActionItemViewModel(
        ProposedAction action,
        Action onSelectionChanged,
        bool isChecklistPlan = false,
        IReadOnlyList<AssigneeOptionViewModel>? availableAssignees = null)
    {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(onSelectionChanged);

        Action = action;
        IsSingleStep = isChecklistPlan && action.Type == ProposedActionType.SplitSubtasks && action.SubTaskTitles?.Count == 1;
        _onSelectionChanged = onSelectionChanged;
        AvailableAssignees = availableAssignees ?? [];
        CanPickAssignee = AvailableAssignees.Count > 0 && action.Type is ProposedActionType.Create or ProposedActionType.Update;

        if (CanPickAssignee)
        {
            _selectedAssignee = AvailableAssignees.FirstOrDefault(a => a.MemberId == action.AssigneeId)
                ?? AvailableAssignees.FirstOrDefault();
        }

        DiffLines = BuildDiffLines(action, CanPickAssignee);
    }

    public ProposedAction Action { get; }

    public Guid ActionId => Action.ActionId;

    public ProposedActionType Type => Action.Type;

    public string BadgeText => Type switch
    {
        ProposedActionType.Create => "新增",
        ProposedActionType.Update => "更新",
        ProposedActionType.Complete => "完成",
        ProposedActionType.Archive => "归档",
        ProposedActionType.SplitSubtasks => "拆分",
        _ => Type.ToString(),
    };

    public bool IsSingleStep { get; }

    public bool CanPickAssignee { get; }

    public IReadOnlyList<AssigneeOptionViewModel> AvailableAssignees { get; }

    public string HeaderTitle => IsSingleStep
        ? Action.SubTaskTitles![0]
        : Type == ProposedActionType.Create
            ? Action.Title ?? "(未命名任务)"
            : Action.TargetTaskTitleSnapshot ?? Action.TargetTaskId?.ToString("D") ?? "(未知任务)";

    public IReadOnlyList<string> DiffLines { get; }

    public string Rationale => Action.Rationale;

    public bool HasRationale => !string.IsNullOrWhiteSpace(Rationale);

    public string DetailText => IsCreate && !string.IsNullOrWhiteSpace(Action.Notes)
        ? $"{Action.Notes}\n\n{Rationale}".Trim()
        : Rationale;

    public bool HasDetails => !string.IsNullOrWhiteSpace(DetailText);

    public bool IsCreate => Type == ProposedActionType.Create;

    public bool IsArchive => Type == ProposedActionType.Archive;

    public bool IsComplete => Type == ProposedActionType.Complete;

    public ProposedAction BuildEffectiveAction()
    {
        if (!CanPickAssignee || SelectedAssignee is null)
        {
            return Action;
        }

        if (SelectedAssignee.MemberId is null)
        {
            return Action with
            {
                AssigneeId = null,
                AssigneeNameSnapshot = null,
                ClearAssignee = Action.Type == ProposedActionType.Update,
            };
        }

        return Action with
        {
            AssigneeId = SelectedAssignee.MemberId,
            AssigneeNameSnapshot = SelectedAssignee.DisplayName,
            ClearAssignee = false,
        };
    }

    partial void OnIsSelectedChanged(bool value) => _onSelectionChanged();

    private static List<string> BuildDiffLines(ProposedAction action, bool canPickAssignee)
    {
        var lines = new List<string>();

        if (action.Type == ProposedActionType.Update && action.Title is not null)
        {
            lines.Add($"标题 → {action.Title}");
        }

        if (!canPickAssignee && !string.IsNullOrWhiteSpace(action.AssigneeNameSnapshot))
        {
            lines.Add($"指派给 → @{action.AssigneeNameSnapshot}");
        }

        var metadata = new List<string>();
        if (action.Priority is { } prio)
        {
            var label = prio switch
            {
                TodoPriority.Urgent => "紧急",
                TodoPriority.High => "高",
                TodoPriority.Low => "低",
                _ => "中",
            };
            metadata.Add($"{label}优先级");
        }

        if (action.ClearDueDate)
        {
            lines.Add("截止日期 → 清除");
        }
        else if (action.DueDate is { } due)
        {
            metadata.Add($"{due.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)} 截止");
        }

        if (action.Tags is { Count: > 0 })
        {
            metadata.Add(string.Join(" ", action.Tags.Select(t => $"#{t}")));
        }

        if (metadata.Count > 0)
        {
            lines.Add(string.Join(" · ", metadata));
        }

        if (action.Type != ProposedActionType.Create && !string.IsNullOrWhiteSpace(action.Notes))
        {
            var notePreview = action.Notes.Length > 72 ? action.Notes[..72] + "..." : action.Notes;
            lines.Add($"备注 → {notePreview}");
        }

        if (action.SubTaskTitles is { Count: > 0 })
        {
            foreach (var sub in action.SubTaskTitles)
            {
                lines.Add($"+ 子任务：{sub}");
            }
        }

        if (action.Type == ProposedActionType.Complete)
        {
            lines.Add("状态 → 已完成");
        }
        else if (action.Type == ProposedActionType.Archive)
        {
            lines.Add("状态 → 已归档");
        }

        return lines;
    }
}
