using TodoAgent.Domain.Models;
using TodoAgent.Domain.Validation;

namespace TodoAgent.Infrastructure.Sync;

public static class MemberTaskUpdate
{
    // Both storage paths enforce the same ownership, version and delegation rules.
    public static AtomicTaskUpdateResult Resolve(TodoItem? current, TodoItem incoming,
        Guid memberId, string memberName, DateTimeOffset? expectedUpdatedAt, DateTimeOffset now)
    {
        if (current is not null)
        {
            if (current.AssigneeId != memberId)
            {
                return new(AtomicTaskUpdateOutcome.Forbidden, null, ErrorMessage: "只能更新指派给自己的任务。");
            }

            if (expectedUpdatedAt is { } expected && current.UpdatedAt != expected.ToUniversalTime())
            {
                return new(AtomicTaskUpdateOutcome.Conflict, null, current.UpdatedAt,
                    $"任务「{current.Title}」已在服务端被更新，请先同步最新快照后再提交修改。");
            }
        }

        if (current is null && !TodoItem.CanTransition(TodoStatus.Pending, incoming.Status))
        {
            throw new DomainException("INVALID_STATUS_TRANSITION", $"Cannot create task directly in status {incoming.Status}.");
        }

        if (current is not null && !current.CanTransitionTo(incoming.Status))
        {
            throw new DomainException("INVALID_STATUS_TRANSITION",
                $"Cannot transition task from {current.Status} to {incoming.Status}.");
        }

        var completedAt = incoming.Status switch
        {
            TodoStatus.Completed => current?.Status == TodoStatus.Completed ? current.CompletedAt ?? now : now,
            TodoStatus.Pending or TodoStatus.InProgress => null,
            _ => current?.CompletedAt,
        };
        var updatedAt = current is not null && now <= current.UpdatedAt ? current.UpdatedAt.AddTicks(1) : now;
        var details = current is { IsDelegated: true } ? current : incoming;
        var task = TodoItem.Rehydrate(incoming.Id, details.Title, incoming.Notes, incoming.Status,
            details.Priority, details.DueDate, incoming.Tags, incoming.SubTasks, current?.CreatedAt ?? now,
            updatedAt, completedAt, memberId, current is null ? memberName : current.AssigneeName,
            current?.AssignedById, current?.AssignedByName, incoming.SequentialChecklist, current?.InboxConfirmed ?? false);
        return new(AtomicTaskUpdateOutcome.Succeeded, task);
    }
}
