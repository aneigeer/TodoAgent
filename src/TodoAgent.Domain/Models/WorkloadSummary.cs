namespace TodoAgent.Domain.Models;

/// <summary>
/// Read-only workload snapshot shared between UI view counters and Agent read tools.
/// </summary>
public sealed record WorkloadSummary(
    DateOnly AsOfDate,
    int TotalActiveCount,
    int PendingCount,
    int InProgressCount,
    int DueTodayCount,
    int OverdueCount,
    int CompletedCount,
    int ArchivedCount,
    int HighOrUrgentActiveCount,
    IReadOnlyDictionary<TodoPriority, int> ActiveByPriority,
    int FutureCount = 0,
    int ConfirmedActiveCount = 0)
{
    public int InboxCount => TotalActiveCount - ConfirmedActiveCount;
}
