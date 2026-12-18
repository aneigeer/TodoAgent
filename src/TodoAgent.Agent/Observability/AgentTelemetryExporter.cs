using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace TodoAgent.Agent.Observability;

public sealed record RecordedTelemetrySpan(
    string TraceId,
    string SpanId,
    string? ParentSpanId,
    string Name,
    DateTimeOffset StartTimeUtc,
    double DurationMs,
    string Status,
    string? StatusDescription,
    IReadOnlyDictionary<string, string?> Tags);

public sealed record RecordedTelemetryMetric(
    string InstrumentName,
    double Value,
    DateTimeOffset TimestampUtc,
    IReadOnlyDictionary<string, string?> Tags);

/// <summary>
/// Non-blocking, batched OpenTelemetry-compatible listener and exporter subscribing to
/// <see cref="AgentTelemetry.ActivitySource"/> and <see cref="AgentTelemetry.Meter"/>.
/// - Zero hot-path disk I/O or lock contention: callbacks only enqueue into a bounded <see cref="Channel{T}"/>.
/// - Background batch processor writes dynamically date-rolled <c>telemetry-YYYYMMDD.jsonl</c> with retention cleanup.
/// - Batched OTLP/HTTP JSON export for BOTH traces (<c>/v1/traces</c>) and metrics (<c>/v1/metrics</c>)
///   when <c>OTEL_EXPORTER_OTLP_ENDPOINT</c> is set.
/// - Supports graceful <see cref="FlushAsync"/> / <see cref="DisposeAsync"/> before process exit.
/// </summary>
public sealed class AgentTelemetryExporter : IAsyncDisposable, IDisposable
{
    private const int MaxInMemoryRecords = 512;
    private const int ChannelCapacity = 2048;
    private const int MaxBatchSize = 64;
    private const int RetentionDays = 14;
    private static readonly TimeSpan FlushInterval = TimeSpan.FromMilliseconds(250);

    private readonly ActivityListener _activityListener;
    private readonly MeterListener _meterListener;
    private readonly string? _jsonlDirectory;
    private readonly string? _otlpEndpoint;
    private readonly HttpClient? _otlpHttpClient;
    private readonly bool _ownsHttpClient;
    private readonly TimeProvider _timeProvider;
    private readonly Channel<TelemetryEnvelope> _channel;
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly Task _workerTask;
    private readonly ConcurrentQueue<RecordedTelemetrySpan> _recentSpans = new();
    private readonly ConcurrentQueue<RecordedTelemetryMetric> _recentMetrics = new();
    private DateOnly _lastRetentionCleanupDate = DateOnly.MinValue;
    private int _disposed;

    public AgentTelemetryExporter(
        string? jsonlDirectory = null,
        string? otlpEndpoint = null,
        HttpClient? otlpHttpClient = null,
        TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        if (!string.IsNullOrWhiteSpace(jsonlDirectory))
        {
            Directory.CreateDirectory(jsonlDirectory);
            _jsonlDirectory = jsonlDirectory;
        }

        _otlpEndpoint = string.IsNullOrWhiteSpace(otlpEndpoint)
            ? Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT")?.Trim()
            : otlpEndpoint.Trim();

        if (!string.IsNullOrWhiteSpace(_otlpEndpoint))
        {
            if (otlpHttpClient is not null)
            {
                _otlpHttpClient = otlpHttpClient;
                _ownsHttpClient = false;
            }
            else
            {
                _otlpHttpClient = new HttpClient(new SocketsHttpHandler
                {
                    PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                })
                {
                    Timeout = TimeSpan.FromSeconds(5),
                };
                _ownsHttpClient = true;
            }
        }

        _channel = Channel.CreateBounded<TelemetryEnvelope>(new BoundedChannelOptions(ChannelCapacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false,
        });

        _workerTask = Task.Run(RunBatchProcessorAsync);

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

    /// <summary>
    /// Current date-rolled JSONL telemetry file path (rolls dynamically across UTC midnight).
    /// </summary>
    public string? JsonlFilePath => _jsonlDirectory is null
        ? null
        : Path.Combine(_jsonlDirectory, $"telemetry-{_timeProvider.GetUtcNow():yyyyMMdd}.jsonl");

    /// <summary>
    /// Flushes all currently enqueued spans and metrics to disk and OTLP before returning.
    /// </summary>
    public async Task FlushAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (_channel.Writer.TryWrite(new TelemetryEnvelope(Span: null, Metric: null, FlushSignal: tcs)))
        {
            await tcs.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _activityListener.Dispose();
        _meterListener.Dispose();
        _channel.Writer.TryComplete();

        try
        {
            await _workerTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch
        {
            _shutdownCts.Cancel();
        }

        _shutdownCts.Dispose();
        if (_ownsHttpClient)
        {
            _otlpHttpClient?.Dispose();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _activityListener.Dispose();
        _meterListener.Dispose();
        _channel.Writer.TryComplete();
        _shutdownCts.Dispose();
        if (_ownsHttpClient)
        {
            _otlpHttpClient?.Dispose();
        }
    }

    private void OnActivityStopped(Activity activity)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var tags = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var kv in activity.TagObjects)
        {
            tags[kv.Key] = kv.Value?.ToString();
        }

        var status = activity.Status switch
        {
            ActivityStatusCode.Error => "ERROR",
            ActivityStatusCode.Ok => "OK",
            _ => "UNSET",
        };

        var span = new RecordedTelemetrySpan(
            TraceId: activity.TraceId.ToString(),
            SpanId: activity.SpanId.ToString(),
            ParentSpanId: activity.ParentSpanId == default ? null : activity.ParentSpanId.ToString(),
            Name: activity.DisplayName,
            StartTimeUtc: new DateTimeOffset(activity.StartTimeUtc, TimeSpan.Zero),
            DurationMs: Math.Round(activity.Duration.TotalMilliseconds, 3),
            Status: status,
            StatusDescription: activity.StatusDescription,
            Tags: tags);

        EnqueueBounded(_recentSpans, span);
        _channel.Writer.TryWrite(new TelemetryEnvelope(Span: span, Metric: null, FlushSignal: null));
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
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var tagDict = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var kv in tags)
        {
            tagDict[kv.Key] = kv.Value?.ToString();
        }

        var metric = new RecordedTelemetryMetric(
            InstrumentName: instrumentName,
            Value: value,
            TimestampUtc: _timeProvider.GetUtcNow(),
            Tags: tagDict);

        EnqueueBounded(_recentMetrics, metric);
        _channel.Writer.TryWrite(new TelemetryEnvelope(Span: null, Metric: metric, FlushSignal: null));
    }

    private async Task RunBatchProcessorAsync()
    {
        var spansBatch = new List<RecordedTelemetrySpan>(MaxBatchSize);
        var metricsBatch = new List<RecordedTelemetryMetric>(MaxBatchSize);
        var flushWaiters = new List<TaskCompletionSource>();

        try
        {
            while (await _channel.Reader.WaitToReadAsync(_shutdownCts.Token).ConfigureAwait(false))
            {
                var batchDeadline = DateTimeOffset.UtcNow + FlushInterval;
                while (_channel.Reader.TryRead(out var env))
                {
                    if (env.Span is not null) spansBatch.Add(env.Span);
                    if (env.Metric is not null) metricsBatch.Add(env.Metric);
                    if (env.FlushSignal is not null) flushWaiters.Add(env.FlushSignal);

                    if (spansBatch.Count + metricsBatch.Count >= MaxBatchSize || flushWaiters.Count > 0 || DateTimeOffset.UtcNow >= batchDeadline)
                    {
                        break;
                    }
                }

                await ExportBatchAsync(spansBatch, metricsBatch).ConfigureAwait(false);
                spansBatch.Clear();
                metricsBatch.Clear();

                foreach (var waiter in flushWaiters)
                {
                    waiter.TrySetResult();
                }

                flushWaiters.Clear();
            }
        }
        catch (OperationCanceledException)
        {
            // Shutdown cancellation.
        }
        finally
        {
            // Drain any remaining items on graceful channel completion.
            while (_channel.Reader.TryRead(out var env))
            {
                if (env.Span is not null) spansBatch.Add(env.Span);
                if (env.Metric is not null) metricsBatch.Add(env.Metric);
                if (env.FlushSignal is not null) flushWaiters.Add(env.FlushSignal);
            }

            if (spansBatch.Count > 0 || metricsBatch.Count > 0)
            {
                await ExportBatchAsync(spansBatch, metricsBatch).ConfigureAwait(false);
            }

            foreach (var waiter in flushWaiters)
            {
                waiter.TrySetResult();
            }
        }
    }

    private async Task ExportBatchAsync(
        List<RecordedTelemetrySpan> spans,
        List<RecordedTelemetryMetric> metrics)
    {
        if (spans.Count == 0 && metrics.Count == 0)
        {
            return;
        }

        if (_jsonlDirectory is not null)
        {
            await WriteJsonlBatchAsync(spans, metrics).ConfigureAwait(false);
        }

        if (_otlpHttpClient is not null && !string.IsNullOrWhiteSpace(_otlpEndpoint))
        {
            if (spans.Count > 0)
            {
                await ExportOtlpTracesBatchAsync(spans).ConfigureAwait(false);
            }

            if (metrics.Count > 0)
            {
                await ExportOtlpMetricsBatchAsync(metrics).ConfigureAwait(false);
            }
        }
    }

    private async Task WriteJsonlBatchAsync(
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
                CleanupExpiredTelemetryFiles(today);
            }

            var filePath = Path.Combine(_jsonlDirectory!, $"telemetry-{nowUtc:yyyyMMdd}.jsonl");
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
        catch
        {
            // Telemetry persistence must never break core business execution.
        }
    }

    private void CleanupExpiredTelemetryFiles(DateOnly todayUtc)
    {
        if (string.IsNullOrWhiteSpace(_jsonlDirectory) || !Directory.Exists(_jsonlDirectory))
        {
            return;
        }

        try
        {
            var cutoff = todayUtc.AddDays(-RetentionDays);
            foreach (var file in Directory.EnumerateFiles(_jsonlDirectory, "telemetry-*.jsonl"))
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

    private async Task ExportOtlpTracesBatchAsync(List<RecordedTelemetrySpan> spans)
    {
        if (_otlpHttpClient is null || string.IsNullOrWhiteSpace(_otlpEndpoint))
        {
            return;
        }

        try
        {
            var baseEndpoint = _otlpEndpoint.TrimEnd('/');
            var endpoint = baseEndpoint.EndsWith("/v1/traces", StringComparison.OrdinalIgnoreCase)
                ? baseEndpoint
                : $"{baseEndpoint}/v1/traces";

            var otlpSpans = spans.Select(span =>
            {
                var startNanos = span.StartTimeUtc.ToUnixTimeMilliseconds() * 1_000_000L;
                var endNanos = startNanos + (long)(span.DurationMs * 1_000_000.0);
                return new
                {
                    traceId = span.TraceId,
                    spanId = span.SpanId,
                    parentSpanId = span.ParentSpanId ?? string.Empty,
                    name = span.Name,
                    startTimeUnixNano = startNanos.ToString(CultureInfo.InvariantCulture),
                    endTimeUnixNano = endNanos.ToString(CultureInfo.InvariantCulture),
                    status = new
                    {
                        code = span.Status == "ERROR" ? 2 : span.Status == "OK" ? 1 : 0,
                        message = span.StatusDescription ?? string.Empty,
                    },
                    attributes = span.Tags.Select(kv => new
                    {
                        key = kv.Key,
                        value = new { stringValue = kv.Value ?? string.Empty },
                    }).ToArray(),
                };
            }).ToArray();

            var payload = new
            {
                resourceSpans = new[]
                {
                    new
                    {
                        resource = BuildOtlpResource(),
                        scopeSpans = new[]
                        {
                            new
                            {
                                scope = new { name = AgentTelemetry.SourceName, version = AgentTelemetry.Version },
                                spans = otlpSpans,
                            },
                        },
                    },
                },
            };

            using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            using var _ = await _otlpHttpClient.PostAsync(endpoint, content).ConfigureAwait(false);
        }
        catch
        {
            // Best-effort OTLP push.
        }
    }

    private async Task ExportOtlpMetricsBatchAsync(List<RecordedTelemetryMetric> metrics)
    {
        if (_otlpHttpClient is null || string.IsNullOrWhiteSpace(_otlpEndpoint))
        {
            return;
        }

        try
        {
            var baseEndpoint = _otlpEndpoint.TrimEnd('/');
            if (baseEndpoint.EndsWith("/v1/traces", StringComparison.OrdinalIgnoreCase))
            {
                baseEndpoint = baseEndpoint[..^"/v1/traces".Length];
            }

            var endpoint = baseEndpoint.EndsWith("/v1/metrics", StringComparison.OrdinalIgnoreCase)
                ? baseEndpoint
                : $"{baseEndpoint}/v1/metrics";

            var otlpMetrics = metrics
                .GroupBy(m => m.InstrumentName, StringComparer.Ordinal)
                .Select(group => new
                {
                    name = group.Key,
                    gauge = new
                    {
                        dataPoints = group.Select(dp => new
                        {
                            timeUnixNano = (dp.TimestampUtc.ToUnixTimeMilliseconds() * 1_000_000L).ToString(CultureInfo.InvariantCulture),
                            asDouble = dp.Value,
                            attributes = dp.Tags.Select(kv => new
                            {
                                key = kv.Key,
                                value = new { stringValue = kv.Value ?? string.Empty },
                            }).ToArray(),
                        }).ToArray(),
                    },
                }).ToArray();

            var payload = new
            {
                resourceMetrics = new[]
                {
                    new
                    {
                        resource = BuildOtlpResource(),
                        scopeMetrics = new[]
                        {
                            new
                            {
                                scope = new { name = AgentTelemetry.SourceName, version = AgentTelemetry.Version },
                                metrics = otlpMetrics,
                            },
                        },
                    },
                },
            };

            using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            using var _ = await _otlpHttpClient.PostAsync(endpoint, content).ConfigureAwait(false);
        }
        catch
        {
            // Best-effort OTLP push.
        }
    }

    private static object BuildOtlpResource() => new
    {
        attributes = new[]
        {
            new { key = "service.name", value = new { stringValue = AgentTelemetry.SourceName } },
            new { key = "service.version", value = new { stringValue = AgentTelemetry.Version } },
        },
    };

    private static void EnqueueBounded<T>(ConcurrentQueue<T> queue, T item)
    {
        queue.Enqueue(item);
        while (queue.Count > MaxInMemoryRecords && queue.TryDequeue(out _))
        {
        }
    }

    private sealed record TelemetryEnvelope(
        RecordedTelemetrySpan? Span,
        RecordedTelemetryMetric? Metric,
        TaskCompletionSource? FlushSignal);
}
