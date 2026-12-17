using TodoAgent.Domain.Team;

namespace TodoAgent.Desktop.ViewModels;

public sealed class AssigneeOptionViewModel
{
    public AssigneeOptionViewModel(Guid? memberId, string displayName, TeamRole? role = null)
    {
        MemberId = memberId;
        DisplayName = displayName;
        Role = role;
    }

    public Guid? MemberId { get; }

    public string DisplayName { get; }

    public TeamRole? Role { get; }

    public override string ToString() => DisplayName;
}

public sealed class TeamMemberWorkloadRowViewModel
{
    public TeamMemberWorkloadRowViewModel(TeamMemberWorkload workload)
    {
        ArgumentNullException.ThrowIfNull(workload);
        MemberId = workload.MemberId;
        Name = workload.MemberName;
        Role = workload.Role;
        Skills = workload.Skills;
        ActiveCount = workload.ActiveCount;
        OverdueCount = workload.OverdueCount;
        CompletedCount = workload.CompletedCount;
    }

    public Guid MemberId { get; }

    public string Name { get; }

    public TeamRole Role { get; }

    public bool IsLeader => Role == TeamRole.Leader;

    public string RoleBadge => IsLeader ? "领导" : "下属";

    public IReadOnlyList<string> Skills { get; }

    public string SkillsDisplay => Skills.Count == 0 ? "通用" : string.Join(" · ", Skills);

    public int ActiveCount { get; }

    public int OverdueCount { get; }

    public int CompletedCount { get; }

    public string LoadSummary => $"进行中 {ActiveCount} · 逾期 {OverdueCount} · 已完 {CompletedCount}";
}
