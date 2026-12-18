using System.Globalization;
using System.Text;
using System.Text.Json;

namespace TodoAgent.Agent.Observability;

/// <summary>
/// Writes batched spans and metrics to date-rolled local JSONL files with retention cleanup.
/// </summary>
internal sealed class JsonlTelemetrySink
{
    private const int RetentionDays = 14;

    private readonly string _directory;
    private readonly TimeProvider _timeProvider;
    private readonly Action<string> _diagnostic;
    private DateOnly _lastRetentionCleanupDate = DateOnly.MinValue;

    public JsonlTelemetrySink(string directory, TimeProvider timeProvider, Action<string> diagnostic)
    {
        Directory.CreateDirectory(directory);
        _directory = directory;
        _timeProvider = timeProvider;
        _diagnostic = diagnostic;
    }

    public string CurrentFilePath =>
        Path.Combine(_directory, $"telemetry-{_timeProvider.GetUtcNow():yyyyMMdd}.jsonl");

    public async Task WriteBatchAsync(
        List<RecordedTelemetrySpan> spans,
        List<RecordedTelemetryMetric> metrics)
    {
        try
        {
            var nowUtc = _timeProvider.GetUtcNow();
            var today = DateOnly.FromDateTime(nowUtc.UtcDateTime);
            if (_lastRetentionCleanupDate != today)
            {
                _lastRetentionCleanupDate = today;
                CleanupExpiredFiles(today);
            }

            var filePath = Path.Combine(_directory, $"telemetry-{nowUtc:yyyyMMdd}.jsonl");
            var sb = new StringBuilder((spans.Count + metrics.Count) * 256);

            foreach (var span in spans)
            {
                sb.AppendLine(JsonSerializer.Serialize(new
                {
                    kind = "span",
                    service = AgentTelemetry.SourceName,
                    version = AgentTelemetry.Version,
                    data = span,
                }));
            }

            foreach (var metric in metrics)
            {
                sb.AppendLine(JsonSerializer.Serialize(new
                {
                    kind = "metric",
                    service = AgentTelemetry.SourceName,
                    version = AgentTelemetry.Version,
                    data = metric,
                }));
            }

            await File.AppendAllTextAsync(filePath, sb.ToString(), Encoding.UTF8).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _diagnostic($"Local telemetry write failed ({ex.GetType().Name}).");
        }
    }

    private void CleanupExpiredFiles(DateOnly todayUtc)
    {
        if (!Directory.Exists(_directory))
        {
            return;
        }

        try
        {
            var cutoff = todayUtc.AddDays(-RetentionDays);
            foreach (var file in Directory.EnumerateFiles(_directory, "telemetry-*.jsonl"))
            {
                var name = Path.GetFileNameWithoutExtension(file);
                if (name.Length == "telemetry-YYYYMMDD".Length
                    && DateOnly.TryParseExact(name["telemetry-".Length..], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var fileDate)
                    && fileDate < cutoff)
                {
                    try { File.Delete(file); } catch { /* best-effort */ }
                }
            }
        }
        catch
        {
            // Best-effort retention cleanup.
        }
    }
}
