using System.Globalization;
using CommunityToolkit.Mvvm.Input;
using TodoAgent.Domain.Models;
using TodoAgent.Domain.Undo;
using TodoAgent.Domain.Validation;

namespace TodoAgent.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    public Task RefreshTasksAsync(Guid? preserveSelectionId = null, CancellationToken cancellationToken = default) =>
        ReloadTasksAsync(preserveSelectionId, keepDraft: false, cancellationToken);

    private Task ReloadTasksAsync(Guid? preserveSelectionId, bool keepDraft, CancellationToken cancellationToken) =>
        TaskWorkspace.ReloadTasksAsync(
            Team.GetEffectiveAssigneeFilterId(),
            includeUnassigned: Team.IsEnterpriseSubordinate,
            preserveSelectionId,
            keepDraft,
            cancellationToken);

    public void SetSearchTextWithoutAutoRefresh(string value) =>
        TaskWorkspace.SetSearchTextWithoutAutoRefresh(value);

    [RelayCommand]
    private async Task SaveNewNoteAsync()
    {
        TaskWorkspace.NewNoteError = null;
        if (string.IsNullOrWhiteSpace(TaskWorkspace.NewNoteBody) && string.IsNullOrWhiteSpace(TaskWorkspace.NewNoteTitle))
        {
            TaskWorkspace.NewNoteError = "写下标题或正文即可保存。";
            return;
        }

        var title = TaskWorkspace.NewNoteTitle;
        if (string.IsNullOrWhiteSpace(title))
        {
            var firstLine = TaskWorkspace.NewNoteBody.Trim().Split(['\r', '\n'], 2)[0];
            var starts = StringInfo.ParseCombiningCharacters(firstLine);
            title = starts.Length > 36 ? firstLine[..starts[36]] + "…" : firstLine;
        }

        try
        {
            var today = DomainRules.GetLocalToday(_timeProvider);
            var item = TodoItem.Create(
                title,
                _timeProvider.GetUtcNow(),
                notes: TaskWorkspace.NewNoteBody,
                dueDate: TaskWorkspace.IsTodaySelected ? today : null);
            await _repository.AddAsync(item).ConfigureAwait(true);
            ResetPersonalNoteFilter();
            TaskWorkspace.NewNoteTitle = TaskWorkspace.NewNoteBody = string.Empty;
            if (!TaskWorkspace.IsTodaySelected)
            {
                TaskWorkspace.SelectedView = TodoViewFilter.Inbox;
            }

            TaskWorkspace.IsWritingNote = false;
            IsAgentSelected = false;
            await RefreshTasksAsync(item.Id).ConfigureAwait(true);
            StatusMessage = "便签已保存";
        }
        catch (DomainException ex)
        {
            TaskWorkspace.NewNoteError = ex.Message;
        }
    }

    [RelayCommand]
    private Task SelectViewAsync(TodoViewFilter view)
    {
        TaskWorkspace.SelectedView = view;
        return RefreshTasksAsync();
    }

    [RelayCommand]
    private void ClearSearch() => TaskWorkspace.SearchText = string.Empty;

    [RelayCommand]
    private Task FilterByTagAsync(string tag)
    {
        var filter = $"#{tag}";
        TaskWorkspace.SetSearchTextWithoutAutoRefresh(TaskWorkspace.SearchText == filter ? string.Empty : filter);
        return RefreshTasksAsync();
    }

    [RelayCommand]
    private async Task QuickAddTaskAsync()
    {
        if (string.IsNullOrWhiteSpace(TaskWorkspace.QuickAddTitle))
        {
            return;
        }

        try
        {
            var today = DomainRules.GetLocalToday(_timeProvider);
            var priority = Enum.IsDefined(typeof(TodoPriority), TaskWorkspace.QuickAddPriorityIndex)
                ? (TodoPriority)TaskWorkspace.QuickAddPriorityIndex
                : TodoPriority.Medium;

            DateOnly? defaultDueDate = TaskWorkspace.SelectedView == TodoViewFilter.Today ? today : null;
            Guid? defaultAssigneeId = Team.IsEnterpriseSubordinate
                ? Team.ActiveTeamMember?.Id
                : Team.SelectedMemberFilter?.MemberId;
            string? defaultAssigneeName = Team.IsEnterpriseSubordinate
                ? Team.ActiveTeamMember?.Name
                : Team.TeamMembers.FirstOrDefault(m => m.Id == defaultAssigneeId)?.Name;

            var item = TodoItem.Create(
                title: TaskWorkspace.QuickAddTitle,
                now: _timeProvider.GetUtcNow(),
                priority: priority,
                dueDate: defaultDueDate,
                assigneeId: defaultAssigneeId,
                assigneeName: defaultAssigneeName,
                assignedById: Team.IsEnterpriseLeader && defaultAssigneeId is not null ? Team.ActiveTeamMember?.Id : null,
                assignedByName: Team.IsEnterpriseLeader && defaultAssigneeId is not null ? Team.ActiveTeamMember?.Name : null);

            await _repository.AddAsync(item).ConfigureAwait(true);
            var syncErr = await Team.NotifySyncAfterLocalMutationAsync(item).ConfigureAwait(true);
            TaskWorkspace.QuickAddTitle = string.Empty;
            TaskWorkspace.SetSearchTextWithoutAutoRefresh(string.Empty);
            IsAgentSelected = false;

            if (TaskWorkspace.SelectedView is TodoViewFilter.Completed or TodoViewFilter.Archived or TodoViewFilter.Overdue)
            {
                TaskWorkspace.SelectedView = TodoViewFilter.Inbox;
            }

            await RefreshTasksAsync(preserveSelectionId: item.Id).ConfigureAwait(true);
            StatusMessage = syncErr ?? $"已创建任务「{item.Title}」";
        }
        catch (DomainException ex)
        {
            StatusMessage = ex.Message;
        }
    }

    [RelayCommand]
    private async Task ToggleTaskCompletionAsync(TodoItemRowViewModel? row)
    {
        if (row is null)
        {
            return;
        }

        var item = row.Model.Clone();
        var now = _timeProvider.GetUtcNow();
        string message;
        if (item.Status == TodoStatus.Completed)
        {
            item.Reopen(now);
            message = $"已重新打开「{item.Title}」";
        }
        else if (item.CanTransitionTo(TodoStatus.Completed))
        {
            item.Complete(now);
            message = $"已完成「{item.Title}」";
        }
        else
        {
            StatusMessage = $"无法从 {item.Status} 直接流转到已完成，请先恢复为待处理。";
            return;
        }

        await _repository.UpdateAsync(item).ConfigureAwait(true);
        var syncErr = await Team.NotifySyncAfterLocalMutationAsync(item).ConfigureAwait(true);
        await RefreshTasksAsync(preserveSelectionId: item.Id).ConfigureAwait(true);
        StatusMessage = syncErr ?? message;
    }

    [RelayCommand]
    private async Task SaveSelectedTaskAsync()
    {
        if (TaskWorkspace.SelectedTask is null)
        {
            return;
        }

        TaskWorkspace.DetailErrorMessage = null;
        try
        {
            var item = TaskWorkspace.SelectedTask.Model.Clone();
            var now = _timeProvider.GetUtcNow();

            DateOnly? parsedDueDate = null;
            var clearDueDate = string.IsNullOrWhiteSpace(TaskWorkspace.EditDueDateText);
            if (!clearDueDate)
            {
                if (!DateOnly.TryParseExact(
                        TaskWorkspace.EditDueDateText.Trim(),
                        "yyyy-MM-dd",
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.None,
                        out var date))
                {
                    TaskWorkspace.DetailErrorMessage = "截止日期格式需为 YYYY-MM-DD（例如 2026-12-20），或留空清除。";
                    return;
                }

                parsedDueDate = date;
            }

            var tags = TaskWorkspace.EditTagsText
                .Split([',', '，', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            var targetPriority = Enum.IsDefined(typeof(TodoPriority), TaskWorkspace.EditPriorityIndex)
                ? (TodoPriority)TaskWorkspace.EditPriorityIndex
                : item.Priority;

            item.UpdateDetails(
                now: now,
                title: TaskWorkspace.EditTitle,
                notes: TaskWorkspace.EditNotes,
                priority: targetPriority,
                dueDate: parsedDueDate,
                clearDueDate: clearDueDate,
                tags: tags);

            var targetStatus = Enum.IsDefined(typeof(TodoStatus), TaskWorkspace.EditStatusIndex)
                ? (TodoStatus)TaskWorkspace.EditStatusIndex
                : item.Status;

            if (targetStatus != item.Status)
            {
                item.TransitionTo(targetStatus, now);
            }

            if (Team.IsEnterpriseLeader && TaskWorkspace.EditSelectedAssignee is not null)
            {
                var chosenId = TaskWorkspace.EditSelectedAssignee.MemberId;
                var chosenName = chosenId is null
                    ? null
                    : Team.TeamMembers.FirstOrDefault(m => m.Id == chosenId)?.Name ?? TaskWorkspace.EditSelectedAssignee.DisplayName;
                item.AssignTo(
                    chosenId,
                    chosenName,
                    chosenId is null ? null : Team.ActiveTeamMember?.Id,
                    chosenId is null ? null : Team.ActiveTeamMember?.Name,
                    now);
            }

            await _repository.UpdateAsync(item).ConfigureAwait(true);
            var syncErr = await Team.NotifySyncAfterLocalMutationAsync(item).ConfigureAwait(true);
            await RefreshTasksAsync(preserveSelectionId: item.Id).ConfigureAwait(true);
            StatusMessage = syncErr ?? $"已保存「{item.Title}」";
        }
        catch (DomainException ex)
        {
            TaskWorkspace.DetailErrorMessage = ex.Message;
        }
    }

    [RelayCommand]
    private void SetEditDueDateOffset(string? offsetText) => TaskWorkspace.SetEditDueDateOffset(offsetText);

    [RelayCommand]
    private async Task AddSubTaskAsync()
    {
        if (TaskWorkspace.SelectedTask is null || string.IsNullOrWhiteSpace(TaskWorkspace.NewSubTaskTitle))
        {
            return;
        }

        TaskWorkspace.DetailErrorMessage = null;
        try
        {
            var item = TaskWorkspace.SelectedTask.Model.Clone();
            var title = TaskWorkspace.NewSubTaskTitle;
            item.AddSubTask(title, _timeProvider.GetUtcNow());
            await SaveChecklistAsync(item, addedTitle: title).ConfigureAwait(true);
        }
        catch (DomainException ex)
        {
            TaskWorkspace.DetailErrorMessage = ex.Message;
        }
    }

    [RelayCommand]
    private async Task ToggleSubTaskAsync(SubTaskItemViewModel? subTask)
    {
        if (TaskWorkspace.SelectedTask is null || subTask is null)
        {
            return;
        }

        var item = TaskWorkspace.SelectedTask.Model.Clone();
        item.ToggleSubTask(subTask.Id, _timeProvider.GetUtcNow());
        await SaveChecklistAsync(item).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task RemoveSubTaskAsync(SubTaskItemViewModel? subTask)
    {
        if (TaskWorkspace.SelectedTask is null || subTask is null)
        {
            return;
        }

        var item = TaskWorkspace.SelectedTask.Model.Clone();
        item.RemoveSubTask(subTask.Id, _timeProvider.GetUtcNow());
        await SaveChecklistAsync(item).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task DeleteTaskAsync(TodoItemRowViewModel? row)
    {
        var target = row ?? TaskWorkspace.SelectedTask;
        if (target is null)
        {
            return;
        }

        if (Team.IsEnterpriseSubordinate && target.IsDelegated)
        {
            StatusMessage = $"「{target.Title}」由领导 {target.AssignedByName} 下发，下属不可直接删除";
            return;
        }

        var deleted = await _repository.DeleteAsync(target.Id).ConfigureAwait(true);
        if (deleted is null)
        {
            return;
        }

        Team.NotifyHostDataChanged();
        var undoBatch = UndoBatch.ForDeletedTask(deleted, _timeProvider.GetUtcNow());
        _undoService.Push(undoBatch);
        await RefreshTasksAsync().ConfigureAwait(true);
        ShowUndoToast($"已删除「{deleted.Title}」");
        StatusMessage = $"已删除「{deleted.Title}」（可按 Ctrl+Z 撤回）";
    }

    [RelayCommand]
    private async Task UndoLatestAsync()
    {
        try
        {
            var undone = await _undoService.UndoLatestAsync().ConfigureAwait(true);
            if (undone is null)
            {
                StatusMessage = "没有可撤回的操作";
                return;
            }

            Team.NotifyHostDataChanged();
            DismissUndoToast();
            await RefreshTasksAsync().ConfigureAwait(true);
            StatusMessage = "已撤回上次操作（可按 Ctrl+Y 重做）";
        }
        catch (DomainException ex)
        {
            StatusMessage = ex.Message;
        }
    }

    [RelayCommand]
    private async Task RedoLatestAsync()
    {
        try
        {
            var redone = await _undoService.RedoLatestAsync().ConfigureAwait(true);
            if (redone is null)
            {
                StatusMessage = "没有可重做的操作";
                return;
            }

            Team.NotifyHostDataChanged();
            await RefreshTasksAsync().ConfigureAwait(true);
            StatusMessage = "已重做上次撤回的操作";
        }
        catch (DomainException ex)
        {
            StatusMessage = ex.Message;
        }
    }

    private async Task SaveChecklistAsync(TodoItem item, string? addedTitle = null)
    {
        await _repository.UpdateAsync(item).ConfigureAwait(true);
        var syncErr = await Team.NotifySyncAfterLocalMutationAsync(item).ConfigureAwait(true);
        if (TaskWorkspace.SelectedTask?.Id == item.Id && addedTitle == TaskWorkspace.NewSubTaskTitle)
        {
            TaskWorkspace.NewSubTaskTitle = string.Empty;
        }

        await ReloadTasksAsync(null, keepDraft: true, CancellationToken.None).ConfigureAwait(true);
        if (syncErr is not null) StatusMessage = syncErr;
    }

    private void ResetPersonalNoteFilter()
    {
        TaskWorkspace.SetSearchTextWithoutAutoRefresh(string.Empty);
        Team.ResetPersonalFilter();
    }
}
