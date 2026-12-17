using TodoAgent.Domain.Abstractions;
using TodoAgent.Domain.Models;
using TodoAgent.Domain.Team;

namespace TodoAgent.Infrastructure.Persistence;

/// <summary>
/// Populates realistic first-launch tasks when the database is empty so reviewers can try search,
/// smart views, and one-click AI agent demos immediately.
/// </summary>
public static class SampleDataSeeder
{
    public static async Task<bool> SeedIfEmptyAsync(
        ITodoRepository repository,
        DateOnly today,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(repository);

        var summary = await repository.GetWorkloadSummaryAsync(today, assigneeId: null, cancellationToken).ConfigureAwait(false);
        var existingTotal = summary.TotalActiveCount + summary.CompletedCount + summary.ArchivedCount;
        if (existingTotal > 0)
        {
            return false;
        }

        var overdueReport = TodoItem.Create(
            title: "提交本周研发周报与里程碑复盘",
            now: now.AddDays(-3),
            notes: "整理本周 Avalonia 客户端进展、SQLite FTS5 性能测试数据和下周计划。",
            priority: TodoPriority.High,
            dueDate: today.AddDays(-2),
            tags: ["work", "weekly"]);

        var overdueExpense = TodoItem.Create(
            title: "补交实验室报销单据与发票扫描件",
            now: now.AddDays(-5),
            notes: "确认 3 张纸质发票编号并上传至学校系统。",
            priority: TodoPriority.Medium,
            dueDate: today.AddDays(-1),
            tags: ["admin", "school"]);

        var todayRelease = TodoItem.Create(
            title: "完成 TodoAgent 架构文档与演示录屏",
            now: now.AddDays(-1),
            notes: "覆盖产品边界、Mermaid 架构图、ADR 选型和一键运行指南。",
            priority: TodoPriority.Urgent,
            dueDate: today,
            tags: ["release", "docs"],
            subTaskTitles: ["绘制架构分层与状态机 Mermaid 图", "验证全新克隆构建与测试全绿"]);

        var complexTask = TodoItem.Create(
            title: "设计并实现 AI Agent 记忆与 MCP 工具扩展方案",
            now: now.AddHours(-6),
            notes: "调研 MCP Server 协议、只读/写权限隔离策略、长任务上下文压缩与离线评测集。",
            priority: TodoPriority.High,
            dueDate: today.AddDays(3),
            tags: ["agent", "architecture"]);

        var upcomingRead = TodoItem.Create(
            title: "阅读 Avalonia 11 渲染管线与内存优化指南",
            now: now.AddHours(-2),
            notes: "关注 Compiled Bindings、虚拟化列表和暗色主题资源切换开销。",
            priority: TodoPriority.Low,
            dueDate: today.AddDays(5),
            tags: ["learning", "avalonia"]);

        var completedSetup = TodoItem.Create(
            title: "初始化 TodoAgent .NET 8 工程骨架与 GitHub Actions CI",
            now: now.AddDays(-4),
            notes: "配置 Directory.Build.props、Ubuntu/Windows 双平台 CI 与架构边界测试。",
            priority: TodoPriority.Medium,
            dueDate: today.AddDays(-3),
            tags: ["engineering", "ci"]);
        completedSetup.Complete(now.AddDays(-3));

        foreach (var item in new[]
                 {
                     overdueReport,
                     overdueExpense,
                     todayRelease,
                     complexTask,
                     upcomingRead,
                     completedSetup,
                 })
        {
            await repository.AddAsync(item, cancellationToken).ConfigureAwait(false);
        }

        return true;
    }

    public static async Task<bool> SeedDefaultTeamIfEmptyAsync(
        ITodoRepository repository,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(repository);

        var existing = await repository.ListTeamMembersAsync(activeOnly: false, cancellationToken).ConfigureAwait(false);
        if (existing.Count > 0)
        {
            return false;
        }

        var members = new[]
        {
            TeamMember.Create("林总监", TeamRole.Leader, now, ["架构", "规划", "评审", "管理"]),
            TeamMember.Create("陈晓", TeamRole.Member, now, ["Avalonia", "UI", "前端", "设计", "文档"]),
            TeamMember.Create("王博", TeamRole.Member, now, ["SQLite", "后端", "性能", "C#", "数据库"]),
            TeamMember.Create("Kenji", TeamRole.Member, now, ["Agent", "AI", "Whisper", "MCP", "测试"]),
        };

        foreach (var member in members)
        {
            await repository.UpsertTeamMemberAsync(member, cancellationToken).ConfigureAwait(false);
        }

        return true;
    }
}
