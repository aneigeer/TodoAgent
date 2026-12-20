using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using TodoAgent.Domain.Abstractions;
using TodoAgent.Domain.Models;
using TodoAgent.Domain.Validation;

namespace TodoAgent.Desktop.ViewModels;

/// <summary>
/// Manages task list queries, smart view badge counts, search/tag filters,
/// selected task/note editing state, subtasks, and in-session note drafts.
/// </summary>
public sealed partial class TaskWorkspaceViewModel : ObservableObject
{
    private readonly ITodoRepository _repository;
    private readonly TimeProvider _timeProvider;
    private readonly Dictionary<Guid, NoteDraft> _noteDrafts = [];
    private readonly Dictionary<Guid, SubTaskItemViewModel> _executedSteps = [];
    private bool _suppressSearchReload;
    private int _refreshVersion;
    public DateOnly? LoadedDate { get; private set; }

    private sealed record NoteDraft(string OriginalTitle, string OriginalNotes, string Title, string Notes);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CurrentViewTitle))]
    [NotifyPropertyChangedFor(nameof(IsInboxSelected))]
    [NotifyPropertyChangedFor(nameof(IsTodaySelected))]
    [NotifyPropertyChangedFor(nameof(IsFutureSelected))]
    [NotifyPropertyChangedFor(nameof(IsOverdueSelected))]
    [NotifyPropertyChangedFor(nameof(IsCompletedSelected))]
    [NotifyPropertyChangedFor(nameof(IsArchivedSelected))]
    private TodoViewFilter _selectedView = TodoViewFilter.Inbox;

    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    private string _quickAddTitle = string.Empty;

    [ObservableProperty]
    private int _quickAddPriorityIndex = (int)TodoPriority.Medium;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedTask))]
    [NotifyPropertyChangedFor(nameof(HasUnsavedText))]
    private TodoItemRowViewModel? _selectedTask;

    [ObservableProperty]
    private bool _isWritingNote;

    [ObservableProperty]
    private string _newNoteTitle = string.Empty;

    [ObservableProperty]
    private string _newNoteBody = string.Empty;

    [ObservableProperty]
    private string? _newNoteError;

    [ObservableProperty]
    private int _inboxCount;

    [ObservableProperty]
    private int _todayCount;

    [ObservableProperty]
    private int _futureCount;

    [ObservableProperty]
    private int _overdueCount;

    [ObservableProperty]
    private int _completedCount;

    [ObservableProperty]
    private int _archivedCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUnsavedText))]
    private string _editTitle = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NoteCharacterCount))]
    [NotifyPropertyChangedFor(nameof(HasUnsavedText))]
    private string _editNotes = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PropertySummary))]
    private int _editStatusIndex;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PropertySummary))]
    private int _editPriorityIndex = (int)TodoPriority.Medium;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PropertySummary))]
    private string _editDueDateText = string.Empty;

    [ObservableProperty]
    private string _editTagsText = string.Empty;

    [ObservableProperty]
    private string _newSubTaskTitle = string.Empty;

    [ObservableProperty]
    private string? _detailErrorMessage;

    [ObservableProperty]
    private AssigneeOptionViewModel? _editSelectedAssignee;

    private IReadOnlyList<AssigneeOptionViewModel> _assigneePickerOptions = [];

    public TaskWorkspaceViewModel(ITodoRepository repository, TimeProvider timeProvider)
    {
        _repository = repository;
        _timeProvider = timeProvider;
    }

    public event EventHandler? SearchTextAutoRefreshRequested;

    public ObservableCollection<TodoItemRowViewModel> Tasks { get; } = [];

    public ObservableCollection<SubTaskItemViewModel> EditSubTasks { get; } = [];

    public void RememberExecution(SubTaskItemViewModel step) => _executedSteps[step.Id] = step;

    public void ForgetExecution(SubTaskItemViewModel step)
    {
        _executedSteps.Remove(step.Id);
        step.ExecutionResult = null;
        step.ExecutionError = null;
    }

    public bool HasSelectedTask => SelectedTask is not null;

    public bool HasUnsavedText => SelectedTask is { } task && (EditTitle != task.Title || EditNotes != task.Notes);

    public int NoteCharacterCount => (EditNotes ?? string.Empty).EnumerateRunes()
        .Count(r => !Rune.IsWhiteSpace(r));

    public string PropertySummary
    {
        get
        {
            var status = EditStatusIndex switch
            {
                1 => "进行中",
                2 => "已完成",
                3 => "已归档",
                _ => "待处理",
            };
            var priority = EditPriorityIndex switch
            {
                0 => "低",
                2 => "高",
                3 => "紧急",
                _ => "中",
            };
            var due = string.IsNullOrWhiteSpace(EditDueDateText) ? "无截止" : EditDueDateText.Trim();
            return $"{status} · {priority} · {due}";
        }
    }

    public bool HasVisibleTags => Tasks.Any(t => t.HasTags);

    public IReadOnlyList<string> VisibleTags => Tasks.SelectMany(t => t.Tags)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Order(StringComparer.OrdinalIgnoreCase)
        .ToArray();

    public bool IsTaskListEmpty => Tasks.Count == 0;

    public bool IsInboxSelected => SelectedView == TodoViewFilter.Inbox;

    public bool IsTodaySelected => SelectedView == TodoViewFilter.Today;

    public bool IsFutureSelected => SelectedView == TodoViewFilter.Future;

    public DateOnly? DefaultDueDate => SelectedView switch
    {
        TodoViewFilter.Today => DomainRules.GetLocalToday(_timeProvider),
        TodoViewFilter.Future => DomainRules.GetLocalToday(_timeProvider).AddDays(1),
        _ => null,
    };

    public bool IsOverdueSelected => SelectedView == TodoViewFilter.Overdue;

    public bool IsCompletedSelected => SelectedView == TodoViewFilter.Completed;

    public bool IsArchivedSelected => SelectedView == TodoViewFilter.Archived;

    public string CurrentViewTitle => SelectedView switch
    {
        TodoViewFilter.Inbox => "收件箱",
        TodoViewFilter.Today => "今日待办",
        TodoViewFilter.Future => "未来待办",
        TodoViewFilter.Overdue => "已逾期",
        TodoViewFilter.Completed => "已完成",
        TodoViewFilter.Archived => "已归档",
        _ => "全部任务",
    };

    public void UpdateAssigneePickerOptions(IReadOnlyList<AssigneeOptionViewModel> options)
    {
        _assigneePickerOptions = options;
        if (SelectedTask is not null)
        {
            EditSelectedAssignee = _assigneePickerOptions.FirstOrDefault(a => a.MemberId == SelectedTask.AssigneeId)
                ?? _assigneePickerOptions.FirstOrDefault();
        }
    }

    public async Task ReloadTasksAsync(
        Guid? effectiveAssigneeId,
        bool includeUnassigned,
        Guid? preserveSelectionId,
        bool keepDraft,
        CancellationToken cancellationToken)
    {
        var version = ++_refreshVersion;
        var today = DomainRules.GetLocalToday(_timeProvider);
        var search = SearchText?.Trim() ?? string.Empty;
        var query = search.StartsWith('#') && search.Length > 1
            ? new TodoQuery(view: SelectedView, tag: search, assigneeId: effectiveAssigneeId)
            : new TodoQuery(view: SelectedView, searchText: search, assigneeId: effectiveAssigneeId);

        query = query with { IncludeUnassigned = includeUnassigned };
        var items = await _repository.QueryAsync(query, today, cancellationToken).ConfigureAwait(true);
        var summary = await _repository
            .GetWorkloadSummaryAsync(today, effectiveAssigneeId, cancellationToken, query.IncludeUnassigned)
            .ConfigureAwait(true);
        if (version != _refreshVersion)
        {
            return;
        }

        LoadedDate = today;
        InboxCount = summary.TotalActiveCount;
        TodayCount = summary.DueTodayCount;
        FutureCount = summary.FutureCount;
        OverdueCount = summary.OverdueCount;
        CompletedCount = summary.CompletedCount;
        ArchivedCount = summary.ArchivedCount;

        var previousId = SelectedTask?.Id;
        var targetSelectId = preserveSelectionId ?? previousId;
        var draft = (EditTitle, EditNotes, EditPriorityIndex, EditStatusIndex, EditDueDateText, EditTagsText, NewSubTaskTitle);

        Tasks.Clear();
        foreach (var item in items)
        {
            Tasks.Add(new TodoItemRowViewModel(item, today));
        }

        OnPropertyChanged(nameof(IsTaskListEmpty));
        OnPropertyChanged(nameof(VisibleTags));
        OnPropertyChanged(nameof(HasVisibleTags));

        SelectedTask = Tasks.FirstOrDefault(t => t.Id == targetSelectId) ?? Tasks.FirstOrDefault();
        if (keepDraft && previousId.HasValue && previousId == SelectedTask?.Id)
        {
            (EditTitle, EditNotes, EditPriorityIndex, EditStatusIndex, EditDueDateText, EditTagsText, NewSubTaskTitle) = draft;
        }
    }

    public void SetEditDueDateOffset(string? offsetText)
    {
        var today = DomainRules.GetLocalToday(_timeProvider);
        if (string.Equals(offsetText, "clear", StringComparison.OrdinalIgnoreCase))
        {
            EditDueDateText = string.Empty;
            return;
        }

        if (int.TryParse(offsetText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var days))
        {
            EditDueDateText = today.AddDays(days).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }
    }

    public void SetSearchTextWithoutAutoRefresh(string value)
    {
        _suppressSearchReload = true;
        try
        {
            SearchText = value;
        }
        finally
        {
            _suppressSearchReload = false;
        }
    }

    partial void OnSearchTextChanged(string value)
    {
        if (_suppressSearchReload)
        {
            return;
        }

        SearchTextAutoRefreshRequested?.Invoke(this, EventArgs.Empty);
    }

    partial void OnSelectedTaskChanging(TodoItemRowViewModel? value)
    {
        if (HasUnsavedText && SelectedTask is { } previous)
        {
            _noteDrafts[previous.Id] = new(previous.Title, previous.Notes, EditTitle, EditNotes);
        }
    }

    partial void OnSelectedTaskChanged(TodoItemRowViewModel? value)
    {
        DetailErrorMessage = null;
        NewSubTaskTitle = string.Empty;
        EditSubTasks.Clear();

        if (value is null)
        {
            EditTitle = string.Empty;
            EditNotes = string.Empty;
            EditStatusIndex = 0;
            EditPriorityIndex = (int)TodoPriority.Medium;
            EditDueDateText = string.Empty;
            EditTagsText = string.Empty;
            return;
        }

        var item = value.Model;
        _noteDrafts.Remove(item.Id, out var draft);
        EditTitle = draft?.OriginalTitle == item.Title ? draft.Title : item.Title;
        EditNotes = draft?.OriginalNotes == item.Notes ? draft.Notes : item.Notes;
        EditStatusIndex = (int)item.Status;
        EditPriorityIndex = (int)item.Priority;
        EditDueDateText = item.DueDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? string.Empty;
        EditTagsText = string.Join(", ", item.Tags);
        EditSelectedAssignee = _assigneePickerOptions.FirstOrDefault(a => a.MemberId == item.AssigneeId)
            ?? _assigneePickerOptions.FirstOrDefault();

        foreach (var sub in item.SubTasks)
        {
            if (_executedSteps.TryGetValue(sub.Id, out var step) && step.Title == sub.Title)
            {
                step.IsCompleted = sub.IsCompleted;
                EditSubTasks.Add(step);
            }
            else
            {
                EditSubTasks.Add(new SubTaskItemViewModel(sub.Id, sub.Title, sub.IsCompleted));
            }
        }
    }
}
