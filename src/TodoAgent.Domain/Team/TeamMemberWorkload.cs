namespace TodoAgent.Domain.Team;

/// <summary>
/// Read-only per-member workload summary used by Leader dashboards and AI delegation tools.
/// </summary>
public sealed record TeamMemberWorkload(
    Guid MemberId,
    string MemberName,
    TeamRole Role,
    IReadOnlyList<string> Skills,
    int ActiveCount,
    int OverdueCount,
    int UrgentOrHighCount,
    int CompletedCount)
{
    public int LoadScore => ActiveCount + (OverdueCount * 2) + UrgentOrHighCount;
}
