using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TodoAgent.Domain.Models;

namespace TodoAgent.Infrastructure.Persistence;

internal static class SqliteTaskRows
{
    private const string IsoDateFormat = "yyyy-MM-dd";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    internal const string SelectItemColumns = """
        id, title, notes, status, priority, due_date, tags_json,
        created_at, updated_at, completed_at,
        assignee_id, assignee_name, assigned_by_id, assigned_by_name, sequential_checklist, inbox_confirmed
        """;

    internal static async Task<TodoItem?> GetByIdInternalAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        Guid id,
        CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = $"""
            SELECT {SelectItemColumns}
            FROM todo_items
            WHERE id = @id
            """;
        cmd.Parameters.AddWithValue("@id", id.ToString("D"));

        return (await ReadItemsAsync(cmd, cancellationToken).ConfigureAwait(false)).FirstOrDefault();
    }

    internal static string FormatDateOnly(DateOnly date) => date.ToString(IsoDateFormat, CultureInfo.InvariantCulture);

    internal static void BindItemParameters(SqliteCommand cmd, TodoItem item)
    {
        var tagsJson = JsonSerializer.Serialize(item.Tags, JsonOptions);
        var tagsText = string.Join(' ', item.Tags);

        cmd.Parameters.AddWithValue("@id", item.Id.ToString("D"));
        cmd.Parameters.AddWithValue("@title", item.Title);
        cmd.Parameters.AddWithValue("@title_key", NormalizeTitleKey(item.Title));
        cmd.Parameters.AddWithValue("@notes", item.Notes);
        cmd.Parameters.AddWithValue("@status", (int)item.Status);
        cmd.Parameters.AddWithValue("@priority", (int)item.Priority);
        cmd.Parameters.AddWithValue("@due_date", item.DueDate is { } d ? FormatDateOnly(d) : DBNull.Value);
        cmd.Parameters.AddWithValue("@tags_json", tagsJson);
        cmd.Parameters.AddWithValue("@tags_text", tagsText);
        cmd.Parameters.AddWithValue("@created_at", item.CreatedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("@updated_at", item.UpdatedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue(
            "@completed_at",
            item.CompletedAt is { } completed
                ? completed.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)
                : DBNull.Value);
        cmd.Parameters.AddWithValue("@assignee_id", item.AssigneeId is { } aid ? aid.ToString("D") : DBNull.Value);
        cmd.Parameters.AddWithValue("@assignee_name", item.AssigneeName ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("@assigned_by_id", item.AssignedById is { } abid ? abid.ToString("D") : DBNull.Value);
        cmd.Parameters.AddWithValue("@assigned_by_name", item.AssignedByName ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("@sequential_checklist", item.SequentialChecklist);
        cmd.Parameters.AddWithValue("@inbox_confirmed", item.InboxConfirmed);
    }

    private static async Task<List<TodoRow>> ReadTodoRowsAsync(SqliteCommand cmd, CancellationToken cancellationToken)
    {
        var rows = new List<TodoRow>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(new TodoRow(
                Id: Guid.Parse(reader.GetString(0)),
                Title: reader.GetString(1),
                Notes: reader.GetString(2),
                Status: (TodoStatus)reader.GetInt32(3),
                Priority: (TodoPriority)reader.GetInt32(4),
                DueDate: reader.IsDBNull(5) ? null : DateOnly.ParseExact(reader.GetString(5), IsoDateFormat, CultureInfo.InvariantCulture),
                TagsJson: reader.GetString(6),
                CreatedAt: DateTimeOffset.Parse(reader.GetString(7), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                UpdatedAt: DateTimeOffset.Parse(reader.GetString(8), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                CompletedAt: reader.IsDBNull(9)
                    ? null
                    : DateTimeOffset.Parse(reader.GetString(9), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                AssigneeId: reader.IsDBNull(10) ? null : Guid.Parse(reader.GetString(10)),
                AssigneeName: reader.IsDBNull(11) ? null : reader.GetString(11),
                AssignedById: reader.IsDBNull(12) ? null : Guid.Parse(reader.GetString(12)),
                AssignedByName: reader.IsDBNull(13) ? null : reader.GetString(13),
                SequentialChecklist: reader.GetBoolean(14),
                InboxConfirmed: reader.GetBoolean(15)));
        }

        return rows;
    }

    internal static async Task<IReadOnlyList<TodoItem>> ReadItemsAsync(SqliteCommand cmd, CancellationToken cancellationToken)
    {
        var rows = await ReadTodoRowsAsync(cmd, cancellationToken).ConfigureAwait(false);
        if (rows.Count == 0)
        {
            return [];
        }

        var subTasksByTaskId = new Dictionary<Guid, List<SubTaskItem>>(rows.Count);
        await using (var subCmd = cmd.Connection!.CreateCommand())
        {
            subCmd.Transaction = cmd.Transaction;
            var placeholders = new List<string>(rows.Count);
            for (var i = 0; i < rows.Count; i++)
            {
                var paramName = $"@tid{i}";
                placeholders.Add(paramName);
                subCmd.Parameters.AddWithValue(paramName, rows[i].Id.ToString("D"));
            }

            subCmd.CommandText = $"""
                SELECT id, task_id, title, is_completed, sort_order
                FROM todo_subtasks
                WHERE task_id IN ({string.Join(", ", placeholders)})
                ORDER BY sort_order ASC
                """;

            await using var reader = await subCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var subId = Guid.Parse(reader.GetString(0));
                var taskId = Guid.Parse(reader.GetString(1));
                var title = reader.GetString(2);
                var isCompleted = reader.GetInt32(3) != 0;
                var sortOrder = reader.GetInt32(4);

                if (!subTasksByTaskId.TryGetValue(taskId, out var list))
                {
                    list = [];
                    subTasksByTaskId[taskId] = list;
                }

                list.Add(SubTaskItem.Rehydrate(subId, title, isCompleted, sortOrder));
            }
        }

        var result = new List<TodoItem>(rows.Count);
        foreach (var row in rows)
        {
            var tags = JsonSerializer.Deserialize<List<string>>(row.TagsJson, JsonOptions) ?? [];
            subTasksByTaskId.TryGetValue(row.Id, out var subTasks);

            result.Add(TodoItem.Rehydrate(
                row.Id,
                row.Title,
                row.Notes,
                row.Status,
                row.Priority,
                row.DueDate,
                tags,
                subTasks,
                row.CreatedAt,
                row.UpdatedAt,
                row.CompletedAt,
                row.AssigneeId,
                row.AssigneeName,
                row.AssignedById,
                row.AssignedByName,
                row.SequentialChecklist,
                row.InboxConfirmed));
        }

        return result;
    }

    private sealed record TodoRow(
        Guid Id,
        string Title,
        string Notes,
        TodoStatus Status,
        TodoPriority Priority,
        DateOnly? DueDate,
        string TagsJson,
        DateTimeOffset CreatedAt,
        DateTimeOffset UpdatedAt,
        DateTimeOffset? CompletedAt,
        Guid? AssigneeId,
        string? AssigneeName,
        Guid? AssignedById,
        string? AssignedByName,
        bool SequentialChecklist,
        bool InboxConfirmed);

    internal static string NormalizeTitleKey(string title) => title.Trim().ToUpperInvariant();
}
