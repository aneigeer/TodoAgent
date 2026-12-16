using TodoAgent.Domain.Validation;

namespace TodoAgent.Domain.Models;

/// <summary>
/// Query specification for smart views and full-text filtering.
/// </summary>
public sealed record TodoQuery
{
    public TodoQuery(
        TodoViewFilter view = TodoViewFilter.Inbox,
        string? searchText = null,
        TodoPriority? priority = null,
        string? tag = null,
        int limit = DomainRules.DefaultQueryLimit)
    {
        View = view;
        SearchText = string.IsNullOrWhiteSpace(searchText) ? null : searchText.Trim();
        Priority = priority;
        Tag = string.IsNullOrWhiteSpace(tag) ? null : tag.Trim().TrimStart('#');
        Limit = DomainRules.ValidateQueryLimit(limit);
    }

    public TodoViewFilter View { get; init; }

    public string? SearchText { get; init; }

    public TodoPriority? Priority { get; init; }

    public string? Tag { get; init; }

    public int Limit { get; init; }
}
