using TodoAgent.Domain.Models;
using TodoAgent.Domain.Validation;

namespace TodoAgent.Tests.Domain;

public sealed class TodoQueryTests
{
    [Fact]
    public void Constructor_ShouldNormalizeSearchTextAndTag()
    {
        var query = new TodoQuery(
            view: TodoViewFilter.Today,
            searchText: "  周报  ",
            priority: TodoPriority.High,
            tag: " #Work ",
            limit: 50);

        Assert.Equal(TodoViewFilter.Today, query.View);
        Assert.Equal("周报", query.SearchText);
        Assert.Equal(TodoPriority.High, query.Priority);
        Assert.Equal("Work", query.Tag);
        Assert.Equal(50, query.Limit);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(1001)]
    public void Constructor_WithInvalidLimit_ShouldThrow(int invalidLimit)
    {
        var ex = Assert.Throws<DomainException>(() => new TodoQuery(limit: invalidLimit));
        Assert.Equal("INVALID_QUERY_LIMIT", ex.Code);
    }
}
