using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text;
using System.Text.Json;

namespace TodoAgent.Agent.Observability;

public sealed record RecordedTelemetrySpan(
    string TraceId,
    string SpanId,
    string? ParentSpanId,
    string Name,
    DateTimeOffset StartTimeUtc,
    double DurationMs,
    IReadOnlyDictionary<string, string?> Tags);

public sealed record RecordedTelemetryMetric(
    string InstrumentName,
    double Value,
    DateTimeOffset TimestampUtc,
    IReadOnlyDictionary<string, string?> Tags);

/// <summary>
/// Real runtime OpenTelemetry-compatible listener and exporter subscribing to
/// <see cref="AgentTelemetry.ActivitySource"/> and <see cref="AgentTelemetry.Meter"/>.
/// Ensures <c>StartActivity()</c> creates real recorded spans (never no-op), persists structured
/// JSONL telemetry records to disk when configured, and optionally forwards spans via OTLP/HTTP JSON
/// when <c>OTEL_EXPORTER_OTLP_ENDPOINT</c> is set.
/// </summary>
public sealed class AgentTelemetryExporter : IDisposable
{
    private const int MaxInMemoryRecords = 512;

    private readonly ActivityListener _activityListener;
    private readonly MeterListener _meterListener;
    private readonly string? _jsonlFilePath;
    private readonly string? _otlpEndpoint;
    private readonly HttpClient? _otlpHttpClient;
    private readonly object _fileGate = new();
    private readonly ConcurrentQueue<RecordedTelemetrySpan> _recentSpans = new();
    private readonly ConcurrentQueue<RecordedTelemetryMetric> _recentMetrics = new();
    private bool _disposed;

    public AgentTelemetryExporter(
        string? jsonlDirectory = null,
        string? otlpEndpoint = null,
        HttpClient? otlpHttpClient = null)
    {
        if (!string.IsNullOrWhiteSpace(jsonlDirectory))
        {
            Directory.CreateDirectory(jsonlDirectory);
            _jsonlFilePath = Path.Combine(
                jsonlDirectory,
                $"telemetry-{DateTimeOffset.UtcNow:yyyyMMdd}.jsonl");
        }

        _otlpEndpoint = string.IsNullOrWhiteSpace(otlpEndpoint)
            ? Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT")?.Trim()
            : otlpEndpoint.Trim();

        if (!string.IsNullOrWhiteSpace(_otlpEndpoint))
        {
            _otlpHttpClient = otlpHttpClient ?? new HttpClient(new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            })
            {
                Timeout = TimeSpan.FromSeconds(5),
            };
        }

        _activityListener = new ActivityListener
        {
            ShouldListenTo = source => string.Equals(source.Name, AgentTelemetry.SourceName, StringComparison.Ordinal),
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = OnActivityStopped,
        };
        ActivitySource.AddActivityListener(_activityListener);

        _meterListener = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (string.Equals(instrument.Meter.Name, AgentTelemetry.SourceName, StringComparison.Ordinal))
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            },
        };
        _meterListener.SetMeasurementEventCallback<long>(OnLongMeasurement);
        _meterListener.SetMeasurementEventCallback<double>(OnDoubleMeasurement);
        _meterListener.Start();
    }

    public IReadOnlyList<RecordedTelemetrySpan> RecentSpans => _recentSpans.ToArray();

    public IReadOnlyList<RecordedTelemetryMetric> RecentMetrics => _recentMetrics.ToArray();

    public string? JsonlFilePath => _jsonlFilePath;

    private void OnActivityStopped(Activity activity)
    {
        var tags = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var kv in activity.TagObjects)
        {
            tags[kv.Key] = kv.Value?.ToString();
        }

        var span = new RecordedTelemetrySpan(
            TraceId: activity.TraceId.ToString(),
            SpanId: activity.SpanId.ToString(),
            ParentSpanId: activity.ParentSpanId == default ? null : activity.ParentSpanId.ToString(),
            Name: activity.DisplayName,
            StartTimeUtc: new DateTimeOffset(activity.StartTimeUtc, TimeSpan.Zero),
            DurationMs: Math.Round(activity.Duration.TotalMilliseconds, 3),
            Tags: tags);

        EnqueueBounded(_recentSpans, span);
        WriteJsonlRecord("span", span);

        if (_otlpHttpClient is not null && !string.IsNullOrWhiteSpace(_otlpEndpoint))
        {
            _ = ExportOtlpSpanBestEffortAsync(span);
        }
    }

    private void OnLongMeasurement(
        Instrument instrument,
        long measurement,
        ReadOnlySpan<KeyValuePair<string, object?>> tags,
        object? state) =>
        RecordMetric(instrument.Name, measurement, tags);

    private void OnDoubleMeasurement(
        Instrument instrument,
        double measurement,
        ReadOnlySpan<KeyValuePair<string, object?>> tags,
        object? state) =>
        RecordMetric(instrument.Name, measurement, tags);

    private void RecordMetric(
        string instrumentName,
        double value,
        ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var tagDict = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var kv in tags)
        {
            tagDict[kv.Key] = kv.Value?.ToString();
        }

        var metric = new RecordedTelemetryMetric(
            InstrumentName: instrumentName,
            Value: value,
            TimestampUtc: DateTimeOffset.UtcNow,
            Tags: tagDict);

        EnqueueBounded(_recentMetrics, metric);
        WriteJsonlRecord("metric", metric);
    }

    private void WriteJsonlRecord<T>(string kind, T payload)
    {
        if (string.IsNullOrWhiteSpace(_jsonlFilePath))
        {
            return;
        }

        try
        {
            var line = JsonSerializer.Serialize(new
            {
                kind,
                service = AgentTelemetry.SourceName,
                version = AgentTelemetry.Version,
                data = payload,
            });
            lock (_fileGate)
            {
                if (_disposed)
                {
                    return;
                }

                File.AppendAllText(_jsonlFilePath, line + Environment.NewLine, Encoding.UTF8);
            }
        }
        catch
        {
            // Telemetry persistence must never break core business execution.
        }
    }

    private async Task ExportOtlpSpanBestEffortAsync(RecordedTelemetrySpan span)
    {
        if (_otlpHttpClient is null || string.IsNullOrWhiteSpace(_otlpEndpoint) || _disposed)
        {
            return;
        }

        try
        {
            var endpoint = _otlpEndpoint.TrimEnd('/').EndsWith("/v1/traces", StringComparison.OrdinalIgnoreCase)
                ? _otlpEndpoint
                : $"{_otlpEndpoint.TrimEnd('/')}/v1/traces";

            var startNanos = span.StartTimeUtc.ToUnixTimeMilliseconds() * 1_000_000L;
            var endNanos = startNanos + (long)(span.DurationMs * 1_000_000.0);
            var otlpPayload = new
            {
                resourceSpans = new[]
                {
                    new
                    {
                        resource = new
                        {
                            attributes = new[]
                            {
                                new { key = "service.name", value = new { stringValue = AgentTelemetry.SourceName } },
                                new { key = "service.version", value = new { stringValue = AgentTelemetry.Version } },
                            },
                        },
                        scopeSpans = new[]
                        {
                            new
                            {
                                scope = new { name = AgentTelemetry.SourceName, version = AgentTelemetry.Version },
                                spans = new[]
                                {
                                    new
                                    {
                                        traceId = span.TraceId,
                                        spanId = span.SpanId,
                                        parentSpanId = span.ParentSpanId ?? string.Empty,
                                        name = span.Name,
                                        startTimeUnixNano = startNanos.ToString(System.Globalization.CultureInfo.InvariantCulture),
                                        endTimeUnixNano = endNanos.ToString(System.Globalization.CultureInfo.InvariantCulture),
                                        attributes = span.Tags.Select(kv => new
                                        {
                                            key = kv.Key,
                                            value = new { stringValue = kv.Value ?? string.Empty },
                                        }).ToArray(),
                                    },
                                },
                            },
                        },
                    },
                },
            };

            using var content = new StringContent(JsonSerializer.Serialize(otlpPayload), Encoding.UTF8, "application/json");
            using var _ = await _otlpHttpClient.PostAsync(endpoint, content).ConfigureAwait(false);
        }
        catch
        {
            // Best-effort OTLP push; never disrupt agent execution.
        }
    }

    private static void EnqueueBounded<T>(ConcurrentQueue<T> queue, T item)
    {
        queue.Enqueue(item);
        while (queue.Count > MaxInMemoryRecords && queue.TryDequeue(out _))
        {
        }
    }

    public void Dispose()
    {
        lock (_fileGate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        _activityListener.Dispose();
        _meterListener.Dispose();
        _otlpHttpClient?.Dispose();
    }
}
