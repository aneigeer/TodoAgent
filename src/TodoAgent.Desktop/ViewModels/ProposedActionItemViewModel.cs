using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using TodoAgent.Domain.Agent;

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

        DiffLines = BuildDiffLines(action);
    }

    public ProposedAction Action { get; }

    public Guid ActionId => Action.ActionId;

    public ProposedActionType Type => Action.Type;

    public string BadgeText => Type switch
    {
        ProposedActionType.Create => "新增 CREATE",
        ProposedActionType.Update => "更新 UPDATE",
        ProposedActionType.Complete => "完成 COMPLETE",
        ProposedActionType.Archive => "归档 ARCHIVE",
        ProposedActionType.SplitSubtasks => "拆分 SPLIT",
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

    private static List<string> BuildDiffLines(ProposedAction action)
    {
        var lines = new List<string>();

        if (action.Type == ProposedActionType.Update && action.Title is not null)
        {
            lines.Add($"标题 → {action.Title}");
        }

        if (!string.IsNullOrWhiteSpace(action.AssigneeNameSnapshot))
        {
            lines.Add($"指派给 → @{action.AssigneeNameSnapshot}");
        }

        if (action.Priority is { } prio)
        {
            lines.Add($"优先级 → {prio}");
        }

        if (action.ClearDueDate)
        {
            lines.Add("截止日期 → 清除");
        }
        else if (action.DueDate is { } due)
        {
            lines.Add($"截止日期 → {due.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}");
        }

        if (action.Tags is { Count: > 0 })
        {
            lines.Add($"标签 → {string.Join(", ", action.Tags.Select(t => $"#{t}"))}");
        }

        if (!string.IsNullOrWhiteSpace(action.Notes))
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
            lines.Add("状态 → Completed");
        }
        else if (action.Type == ProposedActionType.Archive)
        {
            lines.Add("状态 → Archived");
        }

        return lines;
    }
}
