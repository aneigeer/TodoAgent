using TodoAgent.Domain.Validation;

namespace TodoAgent.Domain.Models;

/// <summary>
/// Aggregate root representing a task with lifecycle rules, due-date evaluation, tags, and subtasks.
/// </summary>
public sealed class TodoItem
{
    private readonly List<string> _tags;
    private readonly List<SubTaskItem> _subTasks;

    private TodoItem(
        Guid id,
        string title,
        string notes,
        TodoStatus status,
        TodoPriority priority,
        DateOnly? dueDate,
        List<string> tags,
        List<SubTaskItem> subTasks,
        DateTimeOffset createdAt,
        DateTimeOffset updatedAt,
        DateTimeOffset? completedAt,
        Guid? assigneeId,
        string? assigneeName,
        Guid? assignedById,
        string? assignedByName,
        bool sequentialChecklist = false,
        bool inboxConfirmed = false)
    {
        Id = id;
        Title = title;
        Notes = notes;
        Status = status;
        Priority = priority;
        DueDate = dueDate;
        _tags = tags;
        _subTasks = subTasks;
        CreatedAt = createdAt;
        UpdatedAt = updatedAt;
        CompletedAt = completedAt;
        AssigneeId = assigneeId;
        AssigneeName = assigneeName;
        AssignedById = assignedById;
        AssignedByName = assignedByName;
        SequentialChecklist = sequentialChecklist;
        InboxConfirmed = inboxConfirmed && dueDate.HasValue;
    }

    public Guid Id { get; }

    public string Title { get; private set; }

    public string Notes { get; private set; }

    public TodoStatus Status { get; private set; }

    public TodoPriority Priority { get; private set; }

    public DateOnly? DueDate { get; private set; }

    public IReadOnlyList<string> Tags => _tags;

    public IReadOnlyList<SubTaskItem> SubTasks => _subTasks;

    public bool SequentialChecklist { get; private set; }

    public bool InboxConfirmed { get; private set; }

    public DateTimeOffset CreatedAt { get; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public DateTimeOffset? CompletedAt { get; private set; }

    public Guid? AssigneeId { get; private set; }

    public string? AssigneeName { get; private set; }

    public Guid? AssignedById { get; private set; }

    public string? AssignedByName { get; private set; }

    public bool IsDelegated => AssignedById is not null;

    public bool IsActive => Status is TodoStatus.Pending or TodoStatus.InProgress;

    public static TodoItem Create(
        string title,
        DateTimeOffset now,
        string? notes = null,
        TodoPriority priority = TodoPriority.Medium,
        DateOnly? dueDate = null,
        IEnumerable<string>? tags = null,
        IEnumerable<string>? subTaskTitles = null,
        Guid? assigneeId = null,
        string? assigneeName = null,
        Guid? assignedById = null,
        string? assignedByName = null)
    {
        var utcNow = now.ToUniversalTime();
        var normalizedTitle = DomainRules.NormalizeAndValidateTitle(title);
        var normalizedNotes = DomainRules.NormalizeAndValidateNotes(notes);
        var validatedDueDate = DomainRules.ValidateDueDate(dueDate);
        var normalizedTags = DomainRules.NormalizeAndValidateTags(tags).ToList();

        var subTasks = new List<SubTaskItem>();
        if (subTaskTitles is not null)
        {
            var sortOrder = 0;
            foreach (var subTaskTitle in subTaskTitles)
            {
                subTasks.Add(SubTaskItem.Create(subTaskTitle, sortOrder++));
            }

            if (subTasks.Count > DomainRules.MaxSubTaskCount)
            {
                throw new DomainException(
                    "TOO_MANY_SUBTASKS",
                    $"A task cannot have more than {DomainRules.MaxSubTaskCount} subtasks.");
            }
        }

        return new TodoItem(
            Guid.NewGuid(),
            normalizedTitle,
            normalizedNotes,
            TodoStatus.Pending,
            priority,
            validatedDueDate,
            normalizedTags,
            subTasks,
            utcNow,
            utcNow,
            completedAt: null,
            assigneeId: assigneeId == Guid.Empty ? null : assigneeId,
            assigneeName: string.IsNullOrWhiteSpace(assigneeName) ? null : assigneeName.Trim(),
            assignedById: assignedById == Guid.Empty ? null : assignedById,
            assignedByName: string.IsNullOrWhiteSpace(assignedByName) ? null : assignedByName.Trim());
    }

    public static TodoItem Rehydrate(
        Guid id,
        string title,
        string? notes,
        TodoStatus status,
        TodoPriority priority,
        DateOnly? dueDate,
        IEnumerable<string>? tags,
        IEnumerable<SubTaskItem>? subTasks,
        DateTimeOffset createdAt,
        DateTimeOffset updatedAt,
        DateTimeOffset? completedAt,
        Guid? assigneeId = null,
        string? assigneeName = null,
        Guid? assignedById = null,
        string? assignedByName = null,
        bool sequentialChecklist = false,
        bool inboxConfirmed = false)
    {
        if (id == Guid.Empty)
        {
            throw new DomainException("INVALID_TASK_ID", "Task id cannot be empty.");
        }

        var normalizedTitle = DomainRules.NormalizeAndValidateTitle(title);
        var normalizedNotes = DomainRules.NormalizeAndValidateNotes(notes);
        var validatedDueDate = DomainRules.ValidateDueDate(dueDate);
        var normalizedTags = DomainRules.NormalizeAndValidateTags(tags).ToList();
        var clonedSubTasks = subTasks is null
            ? []
            : subTasks.OrderBy(s => s.SortOrder).Select(s => s.Clone()).ToList();

        if (clonedSubTasks.Count > DomainRules.MaxSubTaskCount)
        {
            throw new DomainException(
                "TOO_MANY_SUBTASKS",
                $"A task cannot have more than {DomainRules.MaxSubTaskCount} subtasks.");
        }

        return new TodoItem(
            id,
            normalizedTitle,
            normalizedNotes,
            status,
            priority,
            validatedDueDate,
            normalizedTags,
            clonedSubTasks,
            createdAt.ToUniversalTime(),
            updatedAt.ToUniversalTime(),
            completedAt?.ToUniversalTime(),
            assigneeId: assigneeId == Guid.Empty ? null : assigneeId,
            assigneeName: string.IsNullOrWhiteSpace(assigneeName) ? null : assigneeName.Trim(),
            assignedById: assignedById == Guid.Empty ? null : assignedById,
            assignedByName: string.IsNullOrWhiteSpace(assignedByName) ? null : assignedByName.Trim(),
            sequentialChecklist: sequentialChecklist,
            inboxConfirmed: inboxConfirmed);
    }

    public static bool CanTransition(TodoStatus from, TodoStatus to)
    {
        if (from == to)
        {
            return true;
        }

        return (from, to) switch
        {
            (TodoStatus.Pending, TodoStatus.InProgress) => true,
            (TodoStatus.Pending, TodoStatus.Completed) => true,
            (TodoStatus.Pending, TodoStatus.Archived) => true,
            (TodoStatus.InProgress, TodoStatus.Pending) => true,
            (TodoStatus.InProgress, TodoStatus.Completed) => true,
            (TodoStatus.InProgress, TodoStatus.Archived) => true,
            (TodoStatus.Completed, TodoStatus.Pending) => true,
            (TodoStatus.Completed, TodoStatus.Archived) => true,
            (TodoStatus.Archived, TodoStatus.Pending) => true,
            _ => false,
        };
    }

    public bool CanTransitionTo(TodoStatus targetStatus) => CanTransition(Status, targetStatus);

    public void TransitionTo(TodoStatus targetStatus, DateTimeOffset now)
    {
        if (!CanTransition(Status, targetStatus))
        {
            throw new DomainException(
                "INVALID_STATUS_TRANSITION",
                $"Cannot transition task from {Status} to {targetStatus}.");
        }

        if (Status == targetStatus)
        {
            return;
        }

        var utcNow = now.ToUniversalTime();
        Status = targetStatus;
        UpdatedAt = utcNow;

        if (targetStatus == TodoStatus.Completed)
        {
            CompletedAt = utcNow;
        }
        else if (targetStatus is TodoStatus.Pending or TodoStatus.InProgress)
        {
            CompletedAt = null;
        }
    }

    public void Start(DateTimeOffset now) => TransitionTo(TodoStatus.InProgress, now);

    public void Complete(DateTimeOffset now) => TransitionTo(TodoStatus.Completed, now);

    public void Reopen(DateTimeOffset now) => TransitionTo(TodoStatus.Pending, now);

    public void Archive(DateTimeOffset now) => TransitionTo(TodoStatus.Archived, now);

    public void UpdateDetails(
        DateTimeOffset now,
        string? title = null,
        string? notes = null,
        TodoPriority? priority = null,
        DateOnly? dueDate = null,
        bool clearDueDate = false,
        IEnumerable<string>? tags = null)
    {
        var changed = false;

        if (title is not null)
        {
            var normalizedTitle = DomainRules.NormalizeAndValidateTitle(title);
            if (!string.Equals(Title, normalizedTitle, StringComparison.Ordinal))
            {
                Title = normalizedTitle;
                changed = true;
            }
        }

        if (notes is not null)
        {
            var normalizedNotes = DomainRules.NormalizeAndValidateNotes(notes);
            if (!string.Equals(Notes, normalizedNotes, StringComparison.Ordinal))
            {
                Notes = normalizedNotes;
                changed = true;
            }
        }

        if (priority is { } nextPriority && Priority != nextPriority)
        {
            Priority = nextPriority;
            changed = true;
        }

        if (clearDueDate)
        {
            if (DueDate is not null)
            {
                DueDate = null;
                InboxConfirmed = false;
                changed = true;
            }
        }
        else if (dueDate is not null)
        {
            var validatedDueDate = DomainRules.ValidateDueDate(dueDate);
            if (DueDate != validatedDueDate)
            {
                DueDate = validatedDueDate;
                changed = true;
            }
        }

        if (tags is not null)
        {
            var normalizedTags = DomainRules.NormalizeAndValidateTags(tags);
            if (!_tags.SequenceEqual(normalizedTags, StringComparer.Ordinal))
            {
                _tags.Clear();
                _tags.AddRange(normalizedTags);
                changed = true;
            }
        }

        if (changed)
        {
            UpdatedAt = now.ToUniversalTime();
        }
    }

    public void AssignTo(
        Guid? assigneeId,
        string? assigneeName,
        Guid? assignedById,
        string? assignedByName,
        DateTimeOffset now)
    {
        var nextAssigneeId = assigneeId == Guid.Empty ? null : assigneeId;
        var nextAssigneeName = nextAssigneeId is null || string.IsNullOrWhiteSpace(assigneeName)
            ? null
            : assigneeName.Trim();
        var nextAssignedById = nextAssigneeId is null || assignedById == Guid.Empty ? null : assignedById;
        var nextAssignedByName = nextAssignedById is null || string.IsNullOrWhiteSpace(assignedByName)
            ? null
            : assignedByName.Trim();

        if (AssigneeId == nextAssigneeId
            && string.Equals(AssigneeName, nextAssigneeName, StringComparison.Ordinal)
            && AssignedById == nextAssignedById
            && string.Equals(AssignedByName, nextAssignedByName, StringComparison.Ordinal))
        {
            return;
        }

        AssigneeId = nextAssigneeId;
        AssigneeName = nextAssigneeName;
        AssignedById = nextAssignedById;
        AssignedByName = nextAssignedByName;
        UpdatedAt = now.ToUniversalTime();
    }

    public SubTaskItem AddSubTask(string title, DateTimeOffset now)
    {
        if (_subTasks.Count >= DomainRules.MaxSubTaskCount)
        {
            throw new DomainException(
                "TOO_MANY_SUBTASKS",
                $"A task cannot have more than {DomainRules.MaxSubTaskCount} subtasks.");
        }

        var nextOrder = _subTasks.Count == 0 ? 0 : _subTasks.Max(s => s.SortOrder) + 1;
        var subTask = SubTaskItem.Create(title, nextOrder);
        _subTasks.Add(subTask);
        UpdatedAt = now.ToUniversalTime();
        return subTask;
    }

    public IReadOnlyList<SubTaskItem> AddSubTasks(IEnumerable<string> titles, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(titles);

        var candidateTitles = titles.ToList();
        if (candidateTitles.Count == 0)
        {
            throw new DomainException("SUBTASKS_REQUIRED", "At least one subtask title is required.");
        }

        if (_subTasks.Count + candidateTitles.Count > DomainRules.MaxSubTaskCount)
        {
            throw new DomainException(
                "TOO_MANY_SUBTASKS",
                $"Adding {candidateTitles.Count} subtasks exceeds the maximum of {DomainRules.MaxSubTaskCount}.");
        }

        var nextOrder = _subTasks.Count == 0 ? 0 : _subTasks.Max(s => s.SortOrder) + 1;
        var created = new List<SubTaskItem>(candidateTitles.Count);
        foreach (var title in candidateTitles)
        {
            created.Add(SubTaskItem.Create(title, nextOrder++));
        }

        _subTasks.AddRange(created);
        UpdatedAt = now.ToUniversalTime();
        return created;
    }

    public void ConfirmInbox(DateOnly today, DateTimeOffset now)
    {
        if (!IsActive || InboxConfirmed)
        {
            return;
        }

        DueDate ??= DomainRules.ValidateDueDate(today);
        InboxConfirmed = true;
        UpdatedAt = now.ToUniversalTime();
    }

    public void SetSequentialChecklist(bool enabled, DateTimeOffset now)
    {
        SequentialChecklist = enabled;
        UpdatedAt = now.ToUniversalTime();
    }

    public bool IsStepLocked(Guid id) => SequentialChecklist
        && _subTasks.TakeWhile(s => s.Id != id).Any(s => !s.IsCompleted);

    public void ToggleSubTask(Guid subTaskId, DateTimeOffset now)
    {
        var subTask = _subTasks.FirstOrDefault(s => s.Id == subTaskId)
            ?? throw new DomainException("SUBTASK_NOT_FOUND", $"Subtask '{subTaskId}' was not found.");

        if (!subTask.IsCompleted && IsStepLocked(subTaskId))
        {
            throw new DomainException("STEP_LOCKED", "请先完成前面的待办。");
        }

        subTask.SetCompleted(!subTask.IsCompleted);
        UpdatedAt = now.ToUniversalTime();
    }

    public void RemoveSubTask(Guid subTaskId, DateTimeOffset now)
    {
        var index = _subTasks.FindIndex(s => s.Id == subTaskId);
        if (index < 0)
        {
            throw new DomainException("SUBTASK_NOT_FOUND", $"Subtask '{subTaskId}' was not found.");
        }

        _subTasks.RemoveAt(index);
        for (var i = 0; i < _subTasks.Count; i++)
        {
            _subTasks[i].SetSortOrder(i);
        }

        UpdatedAt = now.ToUniversalTime();
    }

    public bool IsOverdue(DateOnly today) => IsActive && DueDate is { } due && due < today;

    public bool IsOverdue(TimeProvider timeProvider) => IsOverdue(DomainRules.GetLocalToday(timeProvider));

    public bool IsDueToday(DateOnly today) => IsActive && DueDate is { } due && due == today;

    public bool IsDueToday(TimeProvider timeProvider) => IsDueToday(DomainRules.GetLocalToday(timeProvider));

    public bool MatchesView(TodoViewFilter view, DateOnly today) => view switch
    {
        TodoViewFilter.Inbox => IsActive && !InboxConfirmed,
        TodoViewFilter.Today => IsDueToday(today),
        TodoViewFilter.Future => IsActive && DueDate > today,
        TodoViewFilter.Overdue => IsOverdue(today),
        TodoViewFilter.Completed => Status == TodoStatus.Completed,
        TodoViewFilter.All => Status != TodoStatus.Archived,
        TodoViewFilter.Archived => Status == TodoStatus.Archived,
        _ => false,
    };

    public TodoItem Clone() => new(
        Id,
        Title,
        Notes,
        Status,
        Priority,
        DueDate,
        [.. _tags],
        _subTasks.Select(s => s.Clone()).ToList(),
        CreatedAt,
        UpdatedAt,
        CompletedAt,
        AssigneeId,
        AssigneeName,
        AssignedById,
        AssignedByName,
        SequentialChecklist,
        InboxConfirmed);
}
