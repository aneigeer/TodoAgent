using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Diagnostics.Tracing;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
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
/// - OpenTelemetry SDK OTLP/HTTP Protobuf export for traces (<c>/v1/traces</c>) and metrics (<c>/v1/metrics</c>)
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
    private readonly TracerProvider? _tracer;
    private readonly MeterProvider? _meter;
    private readonly OtlpDiagnostics? _otlpDiagnostics;
    private readonly Action<string> _diagnostic;
    private long _droppedLocalRecords;
    private readonly TimeProvider _timeProvider;
    private readonly Channel<TelemetryEnvelope> _channel;
    private readonly Task _workerTask;
    private readonly ConcurrentQueue<RecordedTelemetrySpan> _recentSpans = new();
    private readonly ConcurrentQueue<RecordedTelemetryMetric> _recentMetrics = new();
    private DateOnly _lastRetentionCleanupDate = DateOnly.MinValue;
    private int _disposed;

    public AgentTelemetryExporter(
        string? jsonlDirectory = null,
        string? otlpEndpoint = null,
        HttpClient? otlpHttpClient = null,
        TimeProvider? timeProvider = null,
        Action<string>? diagnostic = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        _diagnostic = diagnostic ?? (message => Trace.TraceWarning(message));
        if (!string.IsNullOrWhiteSpace(jsonlDirectory))
        {
            Directory.CreateDirectory(jsonlDirectory);
            _jsonlDirectory = jsonlDirectory;
        }

        var endpointText = string.IsNullOrWhiteSpace(otlpEndpoint)
            ? Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT")?.Trim()
            : otlpEndpoint.Trim();
        if (Uri.TryCreate(endpointText, UriKind.Absolute, out var endpoint) && endpoint.Scheme is "http" or "https")
        {
            _otlpDiagnostics = new OtlpDiagnostics(_diagnostic);
            var resource = ResourceBuilder.CreateDefault().AddService(AgentTelemetry.SourceName, serviceVersion: AgentTelemetry.Version);
            _tracer = Sdk.CreateTracerProviderBuilder()
                .SetResourceBuilder(resource)
                .AddSource(AgentTelemetry.SourceName)
                .AddOtlpExporter(options => ConfigureOtlp(options, endpoint, "traces", otlpHttpClient))
                .Build();
            _meter = Sdk.CreateMeterProviderBuilder()
                .SetResourceBuilder(resource)
                .AddMeter(AgentTelemetry.SourceName)
                .AddView("todoagent.agent.run.duration", new ExplicitBucketHistogramConfiguration
                {
                    Boundaries = [10, 25, 50, 100, 250, 500, 1000, 2500, 5000, 10000, 30000, 60000],
                })
                .AddOtlpExporter(options => ConfigureOtlp(options, endpoint, "metrics", otlpHttpClient))
                .Build();
        }
        else if (!string.IsNullOrWhiteSpace(endpointText))
        {
            _diagnostic("OTLP exporter requires a valid HTTP or HTTPS endpoint.");
        }

        _channel = Channel.CreateBounded<TelemetryEnvelope>(new BoundedChannelOptions(ChannelCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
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
        if (Volatile.Read(ref _disposed) != 0) return;

        var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await _channel.Writer.WriteAsync(new TelemetryEnvelope(null, null, barrier), cancellationToken).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
            await _workerTask.WaitAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        await Task.WhenAny(barrier.Task, _workerTask).WaitAsync(cancellationToken).ConfigureAwait(false);
        if (!barrier.Task.IsCompleted)
        {
            await _workerTask.ConfigureAwait(false);
            throw new InvalidOperationException("Telemetry stopped before completing the flush.");
        }

        await Task.Run(FlushOtlp, cancellationToken).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        Dispose();
        await _workerTask.ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _activityListener.Dispose();
        _meterListener.Dispose();
        _channel.Writer.TryComplete();
    }

    public long DroppedLocalRecords => Interlocked.Read(ref _droppedLocalRecords);

    private void EnqueueLocal(TelemetryEnvelope envelope)
    {
        if (!_channel.Writer.TryWrite(envelope))
        {
            Interlocked.Increment(ref _droppedLocalRecords);
        }
    }

    private void FlushOtlp()
    {
        if (_tracer?.ForceFlush(5_000) == false) _diagnostic("OTLP trace flush timed out.");
        if (_meter?.ForceFlush(5_000) == false) _diagnostic("OTLP metric flush timed out.");
    }

    private static void ConfigureOtlp(OtlpExporterOptions options, Uri endpoint, string signal, HttpClient? httpClient)
    {
        var root = endpoint.AbsoluteUri.TrimEnd('/');
        foreach (var suffix in new[] { "/v1/traces", "/v1/metrics" })
        {
            if (root.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                root = root[..^suffix.Length];
                break;
            }
        }

        options.Protocol = OtlpExportProtocol.HttpProtobuf;
        options.Endpoint = new Uri($"{root}/v1/{signal}");
        options.TimeoutMilliseconds = 5_000;
        if (httpClient is not null) options.HttpClientFactory = () => httpClient;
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
        EnqueueLocal(new TelemetryEnvelope(Span: span, Metric: null, FlushSignal: null));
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
        EnqueueLocal(new TelemetryEnvelope(Span: null, Metric: metric, FlushSignal: null));
    }

    private async Task RunBatchProcessorAsync()
    {
        var spansBatch = new List<RecordedTelemetrySpan>(MaxBatchSize);
        var metricsBatch = new List<RecordedTelemetryMetric>(MaxBatchSize);
        var flushWaiters = new List<TaskCompletionSource>();

        try
        {
            while (await _channel.Reader.WaitToReadAsync().ConfigureAwait(false))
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
        finally
        {
            _channel.Writer.TryComplete();
            _tracer?.Dispose();
            _meter?.Dispose();
            _otlpDiagnostics?.Dispose();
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
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _diagnostic($"Local telemetry write failed ({ex.GetType().Name}).");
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

    private sealed class OtlpDiagnostics(Action<string> diagnostic) : EventListener
    {
        protected override void OnEventSourceCreated(EventSource eventSource)
        {
            if (eventSource.Name.StartsWith("OpenTelemetry-Exporter-OpenTelemetryProtocol", StringComparison.Ordinal))
            {
                EnableEvents(eventSource, EventLevel.Warning);
            }
        }

        protected override void OnEventWritten(EventWrittenEventArgs eventData)
        {
            // Exporter event payloads may include a configured URL or response body.
            diagnostic($"OpenTelemetry exporter reported {eventData.EventName ?? eventData.EventId.ToString(CultureInfo.InvariantCulture)}.");
        }
    }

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
