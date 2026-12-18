using System.Collections.Concurrent;
using TodoAgent.Domain.Models;
using TodoAgent.Domain.Team;

namespace TodoAgent.Infrastructure.Sync;

internal sealed record SnapshotReconcilePlan(
    List<TeamMember> MembersToUpsert,
    List<TodoItem> TasksToUpsert,
    List<Guid> TaskIdsToDelete,
    List<SyncConflictEventArgs> Conflicts,
    SyncAppliedEventArgs AppliedArgs);

/// <summary>
/// Reconciles an incoming leader snapshot against local tasks while protecting pending offline edits.
/// </summary>
internal static class LanSnapshotReconciler
{
    public static SnapshotReconcilePlan Reconcile(
        SyncSnapshotResponse snapshot,
        Guid connectedMemberId,
        Dictionary<Guid, TodoItem> existingTasks,
        ConcurrentDictionary<Guid, byte> pendingPushTaskIds,
        ConcurrentDictionary<Guid, DateTimeOffset> lastSyncedServerUpdatedAt)
    {
        var membersToUpsert = snapshot.Members.Select(TeamSyncMapper.FromDto).ToList();
        var remoteIds = new HashSet<Guid>();
        var tasksToUpsert = new List<TodoItem>();
        var taskIdsToDelete = new List<Guid>();
        var conflicts = new List<SyncConflictEventArgs>();
        var newlyDelegatedTitles = new List<string>();
        var added = 0;
        var updated = 0;

        foreach (var taskDto in snapshot.Tasks)
        {
            var remoteTask = TeamSyncMapper.FromDto(taskDto);
            remoteIds.Add(remoteTask.Id);

            if (!existingTasks.TryGetValue(remoteTask.Id, out var localTask))
            {
                tasksToUpsert.Add(remoteTask);
                lastSyncedServerUpdatedAt[remoteTask.Id] = remoteTask.UpdatedAt;
                added++;
                if (remoteTask.IsDelegated)
                {
                    newlyDelegatedTitles.Add(remoteTask.Title);
                }

                continue;
            }

            if (pendingPushTaskIds.ContainsKey(remoteTask.Id))
            {
                if (remoteTask.UpdatedAt > localTask.UpdatedAt)
                {
                    conflicts.Add(new SyncConflictEventArgs(
                        remoteTask.Id,
                        localTask.Title,
                        localTask.UpdatedAt,
                        remoteTask.UpdatedAt,
                        $"任务「{localTask.Title}」存在未推送的本地修改，已保留本地版本避免被远端覆盖。"));
                }

                continue;
            }

            if (localTask.UpdatedAt > remoteTask.UpdatedAt)
            {
                pendingPushTaskIds[localTask.Id] = 0;
                continue;
            }

            if (remoteTask.UpdatedAt > localTask.UpdatedAt)
            {
                tasksToUpsert.Add(remoteTask);
                updated++;
            }

            lastSyncedServerUpdatedAt[remoteTask.Id] = remoteTask.UpdatedAt;
        }

        foreach (var local in existingTasks.Values)
        {
            if (local.AssigneeId != connectedMemberId || !local.IsDelegated || remoteIds.Contains(local.Id))
            {
                continue;
            }

            if (pendingPushTaskIds.ContainsKey(local.Id))
            {
                conflicts.Add(new SyncConflictEventArgs(
                    local.Id,
                    local.Title,
                    local.UpdatedAt,
                    DateTimeOffset.UtcNow,
                    $"任务「{local.Title}」在领导端已被移除，但本地仍有未同步修改，已暂留本地副本。"));
                continue;
            }

            taskIdsToDelete.Add(local.Id);
            lastSyncedServerUpdatedAt.TryRemove(local.Id, out _);
            updated++;
        }

        return new SnapshotReconcilePlan(
            membersToUpsert,
            tasksToUpsert,
            taskIdsToDelete,
            conflicts,
            new SyncAppliedEventArgs(snapshot.Revision, added, updated, newlyDelegatedTitles));
    }
}
