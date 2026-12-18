using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;
using TodoAgent.Domain.Models;

namespace TodoAgent.Infrastructure.Persistence;

internal sealed class SqliteTaskIndex(SqliteConnectionContext context)
{
    public Task<TaskSearchIndexDelta> ReadSearchIndexDeltaAsync(long? previousRevision, CancellationToken cancellationToken) =>
        context.ExecuteAsync(async connection =>
        {
            await using var transaction = connection.BeginTransaction(deferred: true);
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SELECT COALESCE((SELECT MIN(revision) FROM todo_search_changes), 0), COALESCE((SELECT MAX(revision) FROM todo_search_changes), 0)";
            long firstRevision, revision;
            await using (var bounds = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            {
                await bounds.ReadAsync(cancellationToken).ConfigureAwait(false);
                firstRevision = bounds.GetInt64(0);
                revision = bounds.GetInt64(1);
            }

            if (previousRevision == revision)
            {
                return new TaskSearchIndexDelta(revision, false, []);
            }

            var fullSnapshot = previousRevision is null || previousRevision > revision || previousRevision < firstRevision - 1;
            command.CommandText = fullSnapshot
                ? "SELECT id, title, substr(notes, 1, 1000), tags_text, status FROM todo_items"
                : """
                  SELECT c.task_id, t.title, substr(t.notes, 1, 1000), t.tags_text, t.status
                  FROM (SELECT DISTINCT task_id FROM todo_search_changes WHERE revision > @revision) c
                  LEFT JOIN todo_items t ON t.id = c.task_id
                  """;
            if (!fullSnapshot)
            {
                command.Parameters.AddWithValue("@revision", previousRevision!.Value);
            }

            var changes = new List<TaskSearchIndexHeader>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                changes.Add(new TaskSearchIndexHeader(Guid.Parse(reader.GetString(0)),
                    reader.IsDBNull(1) ? null : reader.GetString(1), reader.IsDBNull(2) ? "" : reader.GetString(2),
                    reader.IsDBNull(3) ? "" : reader.GetString(3),
                    reader.IsDBNull(4) ? TodoStatus.Archived : (TodoStatus)reader.GetInt32(4)));
            }

            return new TaskSearchIndexDelta(revision, fullSnapshot, changes);
        }, cancellationToken);

    internal sealed record TaskSearchIndexDelta(long Revision, bool FullSnapshot, IReadOnlyList<TaskSearchIndexHeader> Changes);

    internal sealed record TaskSearchIndexHeader(Guid Id, string? Title, string Notes, string TagsText, TodoStatus Status);

    public async Task<Dictionary<Guid, (string ContentHash, float[] Vector)>> LoadTaskEmbeddingsAsync(
        string modelName,
        CancellationToken cancellationToken = default)
    {
        return await context.ExecuteAsync(async connection =>
        {
            var map = new Dictionary<Guid, (string ContentHash, float[] Vector)>();
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                SELECT task_id, content_hash, vector_blob
                FROM todo_embeddings
                WHERE model = @model
                """;
            cmd.Parameters.AddWithValue("@model", modelName);

            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var taskId = Guid.Parse(reader.GetString(0));
                var hash = reader.GetString(1);
                var blob = (byte[])reader.GetValue(2);
                map[taskId] = (hash, Search.SqliteHybridSearchService.DeserializeFloatArray(blob));
            }

            return map;
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task UpsertTaskEmbeddingsAsync(
        string modelName,
        IReadOnlyList<(Guid TaskId, string ContentHash, float[] Vector)> entries,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        if (entries.Count == 0)
        {
            return;
        }

        await context.WriteAsync(async (connection, transaction) =>
        {
            var updatedIso = now.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
            foreach (var (taskId, contentHash, vector) in entries)
            {
                await using var cmd = connection.CreateCommand();
                cmd.Transaction = transaction;
                cmd.CommandText = """
                    INSERT INTO todo_embeddings (task_id, model, content_hash, dimensions, vector_blob, updated_at)
                    SELECT @task_id, @model, @content_hash, @dimensions, @vector_blob, @updated_at
                    WHERE EXISTS (SELECT 1 FROM todo_items WHERE id = @task_id)
                    ON CONFLICT(task_id, model) DO UPDATE SET
                        content_hash = excluded.content_hash,
                        dimensions = excluded.dimensions,
                        vector_blob = excluded.vector_blob,
                        updated_at = excluded.updated_at
                    """;
                cmd.Parameters.AddWithValue("@task_id", taskId.ToString("D"));
                cmd.Parameters.AddWithValue("@model", modelName);
                cmd.Parameters.AddWithValue("@content_hash", contentHash);
                cmd.Parameters.AddWithValue("@dimensions", vector.Length);
                cmd.Parameters.AddWithValue("@vector_blob", Search.SqliteHybridSearchService.SerializeFloatArray(vector));
                cmd.Parameters.AddWithValue("@updated_at", updatedIso);
                await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task SyncNormalizedTagsAndBigramsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string taskId,
        string title,
        string notes,
        IReadOnlyList<string> tags,
        CancellationToken cancellationToken)
    {
        await using (var delTags = connection.CreateCommand())
        {
            delTags.Transaction = transaction;
            delTags.CommandText = "DELETE FROM todo_tags WHERE task_id = @task_id";
            delTags.Parameters.AddWithValue("@task_id", taskId);
            await delTags.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        var seenTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawTag in tags)
        {
            var normalized = rawTag?.Trim().ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(normalized) || !seenTags.Add(normalized))
            {
                continue;
            }

            await using var insTag = connection.CreateCommand();
            insTag.Transaction = transaction;
            insTag.CommandText = "INSERT OR IGNORE INTO todo_tags (task_id, tag_lower) VALUES (@task_id, @tag)";
            insTag.Parameters.AddWithValue("@task_id", taskId);
            insTag.Parameters.AddWithValue("@tag", normalized);
            await insTag.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await DeleteBigramsInternalAsync(connection, transaction, taskId, cancellationToken).ConfigureAwait(false);

        await using var insFts = connection.CreateCommand();
        insFts.Transaction = transaction;
        insFts.CommandText = """
            INSERT INTO todo_items_fts_bigrams (task_id, title_tokens, notes_tokens, tags_tokens)
            VALUES (@task_id, @title_tokens, @notes_tokens, @tags_tokens)
            """;
        insFts.Parameters.AddWithValue("@task_id", taskId);
        insFts.Parameters.AddWithValue("@title_tokens", TokenizeForBigramFts(title));
        insFts.Parameters.AddWithValue("@notes_tokens", TokenizeForBigramFts(notes));
        insFts.Parameters.AddWithValue("@tags_tokens", TokenizeForBigramFts(string.Join(' ', tags)));
        await insFts.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static async Task DeleteBigramsInternalAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string taskId,
        CancellationToken cancellationToken)
    {
        await using var delFts = connection.CreateCommand();
        delFts.Transaction = transaction;
        delFts.CommandText = "DELETE FROM todo_items_fts_bigrams WHERE task_id = @task_id";
        delFts.Parameters.AddWithValue("@task_id", taskId);
        await delFts.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static string TokenizeForBigramFts(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var tokens = new List<string>();
        var currentLatin = new StringBuilder();
        var currentCjk = new List<char>();

        void FlushLatin()
        {
            if (currentLatin.Length > 0)
            {
                tokens.Add(currentLatin.ToString());
                currentLatin.Clear();
            }
        }

        void FlushCjk()
        {
            if (currentCjk.Count == 0)
            {
                return;
            }

            if (currentCjk.Count == 1)
            {
                tokens.Add(currentCjk[0].ToString());
            }
            else
            {
                for (var i = 0; i < currentCjk.Count - 1; i++)
                {
                    tokens.Add(new string([currentCjk[i], currentCjk[i + 1]]));
                }
            }

            currentCjk.Clear();
        }

        foreach (var ch in text.ToLowerInvariant())
        {
            if (IsCjkChar(ch))
            {
                FlushLatin();
                currentCjk.Add(ch);
            }
            else if (char.IsLetterOrDigit(ch))
            {
                FlushCjk();
                currentLatin.Append(ch);
            }
            else
            {
                FlushLatin();
                FlushCjk();
            }
        }

        FlushLatin();
        FlushCjk();
        return string.Join(' ', tokens);
    }

    private static bool IsCjkChar(char ch) =>
        (ch >= '\u4E00' && ch <= '\u9FFF')
        || (ch >= '\u3400' && ch <= '\u4DBF')
        || (ch >= '\u3040' && ch <= '\u30FF')
        || (ch >= '\uAC00' && ch <= '\uD7AF');
}
