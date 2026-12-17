using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using TodoAgent.Domain.Models;

namespace TodoAgent.Desktop.ViewModels;

public sealed partial class TodoItemRowViewModel : ObservableObject
{
    public TodoItemRowViewModel(TodoItem item, DateOnly today)
    {
        ArgumentNullException.ThrowIfNull(item);
        Model = item;
        Id = item.Id;
        Title = item.Title;
        Notes = item.Notes;
        Status = item.Status;
        Priority = item.Priority;
        DueDate = item.DueDate;
        Tags = item.Tags;
        IsCompleted = item.Status == TodoStatus.Completed;
        IsArchived = item.Status == TodoStatus.Archived;
        IsOverdue = item.IsOverdue(today);
        IsDueToday = item.IsDueToday(today);
        SubTaskTotal = item.SubTasks.Count;
        SubTaskCompleted = item.SubTasks.Count(s => s.IsCompleted);
        AssigneeId = item.AssigneeId;
        AssigneeName = item.AssigneeName;
        AssignedByName = item.AssignedByName;
        IsDelegated = item.IsDelegated;
    }

    public TodoItem Model { get; }

    public Guid Id { get; }

    public string Title { get; }

    public string Notes { get; }

    public string NotesPreview => Notes.ReplaceLineEndings(" ").Trim();

    public string UpdatedDisplay => Model.UpdatedAt.ToLocalTime()
        .ToString("yyyy年M月d日  HH:mm", CultureInfo.InvariantCulture);

    public TodoStatus Status { get; }

    public TodoPriority Priority { get; }

    public DateOnly? DueDate { get; }

    public IReadOnlyList<string> Tags { get; }

    public bool IsCompleted { get; }

    public bool IsArchived { get; }

    public bool IsOverdue { get; }

    public bool IsDueToday { get; }

    public int SubTaskTotal { get; }

    public int SubTaskCompleted { get; }

    public bool HasSubTasks => SubTaskTotal > 0;

    public bool HasDueDate => DueDate is not null;

    public bool HasTags => Tags.Count > 0;

    public Guid? AssigneeId { get; }

    public string? AssigneeName { get; }

    public string? AssignedByName { get; }

    public bool IsDelegated { get; }

    public bool HasAssignee => !string.IsNullOrWhiteSpace(AssigneeName);

    public string AssigneeBadgeDisplay => HasAssignee ? $"@{AssigneeName}" : string.Empty;

    public string DelegatedFromDisplay => IsDelegated && !string.IsNullOrWhiteSpace(AssignedByName)
        ? $"{AssignedByName}派发"
        : string.Empty;

    public string SubTaskProgressDisplay => HasSubTasks ? $"{SubTaskCompleted}/{SubTaskTotal}" : string.Empty;

    public string TagsSummary => HasTags ? string.Join("  ", Tags.Select(t => $"#{t}")) : string.Empty;

    public string PriorityLabel => Priority switch
    {
        TodoPriority.Urgent => "紧急",
        TodoPriority.High => "高",
        TodoPriority.Medium => "中",
        _ => "低",
    };

    public bool IsUrgent => Priority == TodoPriority.Urgent;

    public bool IsHighPriority => Priority == TodoPriority.High;

    public bool IsLowPriority => Priority == TodoPriority.Low;

    public string DueDateDisplay
    {
        get
        {
            if (DueDate is not { } d)
            {
                return string.Empty;
            }

            if (IsOverdue)
            {
                return $"逾期 {d:M月d日}";
            }

            if (IsDueToday)
            {
                return "今天";
            }

            return d.ToString("M月d日", CultureInfo.InvariantCulture);
        }
    }
}
