using TodoAgent.Domain.Validation;

namespace TodoAgent.Domain.Team;

/// <summary>
/// Represents a workspace member (Leader or Subordinate) with normalized skill tags for workload-aware AI delegation.
/// </summary>
public sealed class TeamMember
{
    public const int MaxNameLength = 40;

    private readonly List<string> _skills;

    private TeamMember(
        Guid id,
        string name,
        TeamRole role,
        List<string> skills,
        bool isActive,
        DateTimeOffset createdAt)
    {
        Id = id;
        Name = name;
        Role = role;
        _skills = skills;
        IsActive = isActive;
        CreatedAt = createdAt;
    }

    public Guid Id { get; }

    public string Name { get; private set; }

    public TeamRole Role { get; private set; }

    public IReadOnlyList<string> Skills => _skills;

    public bool IsActive { get; private set; }

    public DateTimeOffset CreatedAt { get; }

    public bool IsLeader => Role == TeamRole.Leader;

    public static TeamMember Create(
        string name,
        TeamRole role,
        DateTimeOffset now,
        IEnumerable<string>? skills = null)
    {
        var normalizedName = NormalizeAndValidateName(name);
        var normalizedSkills = DomainRules.NormalizeAndValidateTags(skills).ToList();
        return new TeamMember(
            Guid.NewGuid(),
            normalizedName,
            role,
            normalizedSkills,
            isActive: true,
            createdAt: now.ToUniversalTime());
    }

    public static TeamMember Rehydrate(
        Guid id,
        string name,
        TeamRole role,
        IEnumerable<string>? skills,
        bool isActive,
        DateTimeOffset createdAt)
    {
        if (id == Guid.Empty)
        {
            throw new DomainException("INVALID_MEMBER_ID", "Team member id cannot be empty.");
        }

        var normalizedName = NormalizeAndValidateName(name);
        var normalizedSkills = DomainRules.NormalizeAndValidateTags(skills).ToList();
        return new TeamMember(id, normalizedName, role, normalizedSkills, isActive, createdAt.ToUniversalTime());
    }

    public void UpdateProfile(string name, TeamRole role, IEnumerable<string>? skills, bool isActive = true)
    {
        Name = NormalizeAndValidateName(name);
        Role = role;
        _skills.Clear();
        _skills.AddRange(DomainRules.NormalizeAndValidateTags(skills));
        IsActive = isActive;
    }

    public TeamMember Clone() => new(Id, Name, Role, [.. _skills], IsActive, CreatedAt);

    private static string NormalizeAndValidateName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new DomainException("MEMBER_NAME_REQUIRED", "成员姓名不能为空。");
        }

        var normalized = name.Trim();
        if (normalized.Length > MaxNameLength)
        {
            throw new DomainException("MEMBER_NAME_TOO_LONG", $"成员姓名不能超过 {MaxNameLength} 个字符。");
        }

        return normalized;
    }
}
