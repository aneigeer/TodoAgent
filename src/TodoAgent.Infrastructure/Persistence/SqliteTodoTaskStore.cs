using TodoAgent.Domain.Validation;
using static TodoAgent.Infrastructure.Persistence.SqliteTaskRows;
using Microsoft.Data.Sqlite;
using TodoAgent.Domain.Models;

namespace TodoAgent.Infrastructure.Persistence;

internal sealed class SqliteTodoTaskStore(SqliteConnectionContext context)
{
    public Task AddAsync(TodoItem item, CancellationToken cancellationToken) =>
        SaveAsync(item, WriteMode.Insert, cancellationToken);

    public Task UpdateAsync(TodoItem item, CancellationToken cancellationToken) =>
        SaveAsync(item, WriteMode.Update, cancellationToken);

    public Task UpsertSnapshotAsync(TodoItem item, CancellationToken cancellationToken) =>
        SaveAsync(item, WriteMode.Upsert, cancellationToken);

    internal enum WriteMode { Insert, Update, Upsert }

    private Task SaveAsync(TodoItem item, WriteMode mode, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);
        return context.WriteAsync((connection, transaction) =>
            SaveAsync(connection, transaction, item, mode, cancellationToken), cancellationToken);
    }

    public async Task<TodoItem?> DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        return await context.WriteAsync(async (connection, transaction) =>
        {
            var existing = await GetByIdInternalAsync(connection, transaction, id, cancellationToken)
                .ConfigureAwait(false);

            if (existing is null)
            {
                return null;
            }

            await DeleteItemByIdInternalAsync(connection, transaction, id, cancellationToken).ConfigureAwait(false);
            return existing;
        }, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task SaveAsync(SqliteConnection connection, SqliteTransaction transaction,
        TodoItem item, WriteMode mode, CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        BindItemParameters(cmd, item);
        cmd.CommandText = mode == WriteMode.Insert ? InsertSql : UpdateSql;
        if (await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0)
        {
            if (mode != WriteMode.Upsert)
            {
                throw new DomainException("TASK_NOT_FOUND", $"Task '{item.Id}' was not found.");
            }

            cmd.CommandText = InsertSql;
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await SqliteTaskIndex.SyncNormalizedTagsAndBigramsAsync(connection, transaction, item.Id.ToString("D"),
            item.Title, item.Notes, item.Tags, cancellationToken).ConfigureAwait(false);
        await ReplaceSubTasksAsync(connection, transaction, item, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task DeleteItemByIdInternalAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Guid id,
        CancellationToken cancellationToken)
    {
        var idStr = id.ToString("D");
        await SqliteTaskIndex.DeleteBigramsInternalAsync(connection, transaction, idStr, cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "DELETE FROM todo_items WHERE id = @id";
        cmd.Parameters.AddWithValue("@id", idStr);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private const string InsertSql = """
            INSERT INTO todo_items (
                id, title, title_key, notes, status, priority, due_date, tags_json, tags_text,
                created_at, updated_at, completed_at,
                assignee_id, assignee_name, assigned_by_id, assigned_by_name
            ) VALUES (
                @id, @title, @title_key, @notes, @status, @priority, @due_date, @tags_json, @tags_text,
                @created_at, @updated_at, @completed_at,
                @assignee_id, @assignee_name, @assigned_by_id, @assigned_by_name
            )
            """;

    private const string UpdateSql = """
            UPDATE todo_items
            SET
                title = @title,
                title_key = @title_key,
                notes = @notes,
                status = @status,
                priority = @priority,
                due_date = @due_date,
                tags_json = @tags_json,
                tags_text = @tags_text,
                created_at = @created_at,
                updated_at = @updated_at,
                completed_at = @completed_at,
                assignee_id = @assignee_id,
                assignee_name = @assignee_name,
                assigned_by_id = @assigned_by_id,
                assigned_by_name = @assigned_by_name
            WHERE id = @id
            """;

    private static async Task ReplaceSubTasksAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        TodoItem item,
        CancellationToken cancellationToken)
    {
        await using (var deleteCmd = connection.CreateCommand())
        {
            deleteCmd.Transaction = transaction;
            deleteCmd.CommandText = "DELETE FROM todo_subtasks WHERE task_id = @task_id";
            deleteCmd.Parameters.AddWithValue("@task_id", item.Id.ToString("D"));
            await deleteCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        foreach (var subTask in item.SubTasks)
        {
            await using var insertCmd = connection.CreateCommand();
            insertCmd.Transaction = transaction;
            insertCmd.CommandText = """
                INSERT INTO todo_subtasks (id, task_id, title, is_completed, sort_order)
                VALUES (@id, @task_id, @title, @is_completed, @sort_order)
                """;
            insertCmd.Parameters.AddWithValue("@id", subTask.Id.ToString("D"));
            insertCmd.Parameters.AddWithValue("@task_id", item.Id.ToString("D"));
            insertCmd.Parameters.AddWithValue("@title", subTask.Title);
            insertCmd.Parameters.AddWithValue("@is_completed", subTask.IsCompleted ? 1 : 0);
            insertCmd.Parameters.AddWithValue("@sort_order", subTask.SortOrder);
            await insertCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}
