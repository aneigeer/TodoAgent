using TodoAgent.Domain.Models;
using TodoAgent.Domain.Validation;

namespace TodoAgent.Tests.Domain;

public sealed class TodoItemTests
{
    private static readonly DateTimeOffset BaseUtc = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Create_ShouldNormalizeFieldsAndTags()
    {
        var item = TodoItem.Create(
            title: "  Prepare Kumamoto lab presentation  ",
            now: BaseUtc,
            notes: "  Include architecture diagram  ",
            priority: TodoPriority.High,
            dueDate: new DateOnly(2026, 12, 18),
            tags: ["#Work", " work ", "Agent", "  ", "#"],
            subTaskTitles: ["Draft outline", "Export slides"]);

        Assert.NotEqual(Guid.Empty, item.Id);
        Assert.Equal("Prepare Kumamoto lab presentation", item.Title);
        Assert.Equal("Include architecture diagram", item.Notes);
        Assert.Equal(TodoStatus.Pending, item.Status);
        Assert.Equal(TodoPriority.High, item.Priority);
        Assert.Equal(new DateOnly(2026, 12, 18), item.DueDate);
        Assert.Equal(["Work", "Agent"], item.Tags);
        Assert.Equal(2, item.SubTasks.Count);
        Assert.Equal(0, item.SubTasks[0].SortOrder);
        Assert.Equal(1, item.SubTasks[1].SortOrder);
        Assert.Equal(BaseUtc, item.CreatedAt);
        Assert.Equal(BaseUtc, item.UpdatedAt);
        Assert.Null(item.CompletedAt);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("    ")]
    public void Create_WithEmptyTitle_ShouldThrowTitleRequired(string? title)
    {
        var ex = Assert.Throws<DomainException>(() => TodoItem.Create(title!, BaseUtc));
        Assert.Equal("TITLE_REQUIRED", ex.Code);
    }

    [Fact]
    public void Create_WithTooLongTitle_ShouldThrowTitleTooLong()
    {
        var longTitle = new string('a', DomainRules.MaxTitleLength + 1);

        var ex = Assert.Throws<DomainException>(() => TodoItem.Create(longTitle, BaseUtc));
        Assert.Equal("TITLE_TOO_LONG", ex.Code);
    }

    [Theory]
    [InlineData(1999, 12, 31)]
    [InlineData(2101, 1, 1)]
    public void Create_WithOutOfRangeDueDate_ShouldThrowDueDateOutOfRange(int year, int month, int day)
    {
        var ex = Assert.Throws<DomainException>(() =>
            TodoItem.Create("Check date", BaseUtc, dueDate: new DateOnly(year, month, day)));

        Assert.Equal("DUE_DATE_OUT_OF_RANGE", ex.Code);
    }

    [Fact]
    public void Create_WithMoreThanMaxTags_ShouldThrowTooManyTags()
    {
        var tags = Enumerable.Range(1, DomainRules.MaxTagCount + 1).Select(i => $"tag-{i}");

        var ex = Assert.Throws<DomainException>(() => TodoItem.Create("Tag overflow", BaseUtc, tags: tags));
        Assert.Equal("TOO_MANY_TAGS", ex.Code);
    }

    [Fact]
    public void StatusLifecycle_ShouldFollowValidTransitionsAndTrackCompletedAt()
    {
        var item = TodoItem.Create("Ship module 2", BaseUtc);
        var t1 = BaseUtc.AddMinutes(5);
        var t2 = BaseUtc.AddMinutes(10);
        var t3 = BaseUtc.AddMinutes(15);
        var t4 = BaseUtc.AddMinutes(20);
        var t5 = BaseUtc.AddMinutes(25);

        item.Start(t1);
        Assert.Equal(TodoStatus.InProgress, item.Status);
        Assert.Equal(t1, item.UpdatedAt);
        Assert.Null(item.CompletedAt);

        item.Complete(t2);
        Assert.Equal(TodoStatus.Completed, item.Status);
        Assert.Equal(t2, item.CompletedAt);
        Assert.Equal(t2, item.UpdatedAt);

        item.Reopen(t3);
        Assert.Equal(TodoStatus.Pending, item.Status);
        Assert.Null(item.CompletedAt);
        Assert.Equal(t3, item.UpdatedAt);

        item.Archive(t4);
        Assert.Equal(TodoStatus.Archived, item.Status);

        var invalidDirectComplete = Assert.Throws<DomainException>(() => item.Complete(t5));
        Assert.Equal("INVALID_STATUS_TRANSITION", invalidDirectComplete.Code);

        var invalidDirectStart = Assert.Throws<DomainException>(() => item.Start(t5));
        Assert.Equal("INVALID_STATUS_TRANSITION", invalidDirectStart.Code);

        item.Reopen(t5);
        Assert.Equal(TodoStatus.Pending, item.Status);
    }

    [Fact]
    public void OverdueAndToday_ShouldUseTimeProviderLocalDateAndIgnoreInactiveTasks()
    {
        // UTC is 2026-12-16 16:30, while JST (+09:00) is already 2026-12-17 01:30.
        var jst = TimeZoneInfo.CreateCustomTimeZone("JST", TimeSpan.FromHours(9), "JST", "JST");
        var timeProvider = new FixedTimeProvider(new DateTimeOffset(2026, 12, 16, 16, 30, 0, TimeSpan.Zero), jst);
        var localToday = DomainRules.GetLocalToday(timeProvider);
        Assert.Equal(new DateOnly(2026, 12, 17), localToday);

        var overdueTask = TodoItem.Create("Due Dec 16", BaseUtc, dueDate: new DateOnly(2026, 12, 16));
        var todayTask = TodoItem.Create("Due Dec 17", BaseUtc, dueDate: new DateOnly(2026, 12, 17));
        var futureTask = TodoItem.Create("Due Dec 18", BaseUtc, dueDate: new DateOnly(2026, 12, 18));

        Assert.True(overdueTask.IsOverdue(timeProvider));
        Assert.True(overdueTask.MatchesView(TodoViewFilter.Overdue, localToday));
        Assert.False(overdueTask.MatchesView(TodoViewFilter.Today, localToday));

        Assert.True(todayTask.IsDueToday(timeProvider));
        Assert.False(todayTask.IsOverdue(timeProvider));
        Assert.True(todayTask.MatchesView(TodoViewFilter.Today, localToday));

        Assert.False(futureTask.IsOverdue(timeProvider));
        Assert.False(futureTask.IsDueToday(timeProvider));
        Assert.True(futureTask.MatchesView(TodoViewFilter.Inbox, localToday));

        // Completed or archived tasks are never overdue.
        overdueTask.Complete(BaseUtc.AddHours(1));
        Assert.False(overdueTask.IsOverdue(timeProvider));
        Assert.True(overdueTask.MatchesView(TodoViewFilter.Completed, localToday));
    }

    [Fact]
    public void UpdateDetails_ShouldSupportClearDueDateAndIgnoreNoOpChanges()
    {
        var item = TodoItem.Create("Initial", BaseUtc, dueDate: new DateOnly(2026, 12, 20));

        // No-op update must not advance UpdatedAt.
        item.UpdateDetails(BaseUtc.AddMinutes(5), title: "Initial");
        Assert.Equal(BaseUtc, item.UpdatedAt);

        var updateTime = BaseUtc.AddMinutes(10);
        item.UpdateDetails(
            updateTime,
            title: "Updated",
            notes: "Refined scope",
            priority: TodoPriority.Urgent,
            clearDueDate: true,
            tags: ["urgent", "release"]);

        Assert.Equal("Updated", item.Title);
        Assert.Equal("Refined scope", item.Notes);
        Assert.Equal(TodoPriority.Urgent, item.Priority);
        Assert.Null(item.DueDate);
        Assert.Equal(["urgent", "release"], item.Tags);
        Assert.Equal(updateTime, item.UpdatedAt);
    }

    [Fact]
    public void SubTasks_ShouldSupportSplitToggleRemoveAndReindex()
    {
        var item = TodoItem.Create("Build SQLite repository", BaseUtc);
        var added = item.AddSubTasks(["Create schema", "Add FTS5 table", "Write rollback test"], BaseUtc.AddMinutes(1));

        Assert.Equal(3, added.Count);
        Assert.Equal(3, item.SubTasks.Count);

        item.ToggleSubTask(added[1].Id, BaseUtc.AddMinutes(2));
        Assert.True(item.SubTasks[1].IsCompleted);

        item.RemoveSubTask(added[0].Id, BaseUtc.AddMinutes(3));
        Assert.Equal(2, item.SubTasks.Count);
        Assert.Equal(0, item.SubTasks[0].SortOrder);
        Assert.Equal(1, item.SubTasks[1].SortOrder);
        Assert.Equal("Add FTS5 table", item.SubTasks[0].Title);
    }

    [Fact]
    public void Clone_ShouldIsolateTagsAndSubTasksFromSubsequentMutations()
    {
        var original = TodoItem.Create(
            "Snapshot target",
            BaseUtc,
            tags: ["alpha"],
            subTaskTitles: ["Step 1"]);

        var snapshot = original.Clone();

        original.UpdateDetails(BaseUtc.AddMinutes(1), title: "Mutated", tags: ["beta"]);
        original.ToggleSubTask(original.SubTasks[0].Id, BaseUtc.AddMinutes(2));

        Assert.Equal("Snapshot target", snapshot.Title);
        Assert.Equal(["alpha"], snapshot.Tags);
        Assert.False(snapshot.SubTasks[0].IsCompleted);
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow, TimeZoneInfo localTimeZone) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;

        public override TimeZoneInfo LocalTimeZone => localTimeZone;
    }
}
