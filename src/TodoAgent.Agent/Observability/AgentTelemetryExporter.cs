using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Diagnostics.Tracing;
using System.Globalization;
using System.Threading.Channels;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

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
/// Non-blocking, batched OpenTelemetry listener and exporter subscribing to
/// <see cref="AgentTelemetry.ActivitySource"/> and <see cref="AgentTelemetry.Meter"/>.
/// Writes local date-rolled JSONL via <see cref="JsonlTelemetrySink"/> and exports OTLP/HTTP Protobuf
/// when <c>OTEL_EXPORTER_OTLP_ENDPOINT</c> is configured.
/// </summary>
public sealed class AgentTelemetryExporter : IAsyncDisposable, IDisposable
{
    private const int MaxInMemoryRecords = 512;
    private const int ChannelCapacity = 2048;
    private const int MaxBatchSize = 64;
    private static readonly TimeSpan FlushInterval = TimeSpan.FromMilliseconds(250);

    private readonly ActivityListener _activityListener;
    private readonly MeterListener _meterListener;
    private readonly JsonlTelemetrySink? _jsonlSink;
    private readonly TracerProvider? _tracer;
    private readonly MeterProvider? _meter;
    private readonly OtlpDiagnostics? _otlpDiagnostics;
    private readonly Action<string> _diagnostic;
    private readonly TimeProvider _timeProvider;
    private readonly Channel<TelemetryEnvelope> _channel;
    private readonly Task _workerTask;
    private readonly ConcurrentQueue<RecordedTelemetrySpan> _recentSpans = new();
    private readonly ConcurrentQueue<RecordedTelemetryMetric> _recentMetrics = new();
    private long _droppedLocalRecords;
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
            _jsonlSink = new JsonlTelemetrySink(jsonlDirectory, _timeProvider, _diagnostic);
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
        _meterListener.SetMeasurementEventCallback<long>((inst, val, tags, _) => RecordMetric(inst.Name, val, tags));
        _meterListener.SetMeasurementEventCallback<double>((inst, val, tags, _) => RecordMetric(inst.Name, val, tags));
        _meterListener.Start();
    }

    public IReadOnlyList<RecordedTelemetrySpan> RecentSpans => _recentSpans.ToArray();

    public IReadOnlyList<RecordedTelemetryMetric> RecentMetrics => _recentMetrics.ToArray();

    public string? JsonlFilePath => _jsonlSink?.CurrentFilePath;

    public long DroppedLocalRecords => Interlocked.Read(ref _droppedLocalRecords);

    public async Task FlushAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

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
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _activityListener.Dispose();
        _meterListener.Dispose();
        _channel.Writer.TryComplete();
    }

    private void EnqueueLocal(TelemetryEnvelope envelope)
    {
        if (!_channel.Writer.TryWrite(envelope))
        {
            Interlocked.Increment(ref _droppedLocalRecords);
        }
    }

    private void FlushOtlp()
    {
        if (_tracer?.ForceFlush(5_000) == false)
        {
            _diagnostic("OTLP trace flush timed out.");
        }

        if (_meter?.ForceFlush(5_000) == false)
        {
            _diagnostic("OTLP metric flush timed out.");
        }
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
        if (httpClient is not null)
        {
            options.HttpClientFactory = () => httpClient;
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

        var span = new RecordedTelemetrySpan(
            TraceId: activity.TraceId.ToString(),
            SpanId: activity.SpanId.ToString(),
            ParentSpanId: activity.ParentSpanId == default ? null : activity.ParentSpanId.ToString(),
            Name: activity.DisplayName,
            StartTimeUtc: new DateTimeOffset(activity.StartTimeUtc, TimeSpan.Zero),
            DurationMs: Math.Round(activity.Duration.TotalMilliseconds, 3),
            Status: activity.Status switch { ActivityStatusCode.Error => "ERROR", ActivityStatusCode.Ok => "OK", _ => "UNSET" },
            StatusDescription: activity.StatusDescription,
            Tags: tags);

        EnqueueBounded(_recentSpans, span);
        EnqueueLocal(new TelemetryEnvelope(span, null, null));
    }

    private void RecordMetric(string instrumentName, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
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

        var metric = new RecordedTelemetryMetric(instrumentName, value, _timeProvider.GetUtcNow(), tagDict);
        EnqueueBounded(_recentMetrics, metric);
        EnqueueLocal(new TelemetryEnvelope(null, metric, null));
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
                    if (env.Span is not null)
                    {
                        spansBatch.Add(env.Span);
                    }

                    if (env.Metric is not null)
                    {
                        metricsBatch.Add(env.Metric);
                    }

                    if (env.FlushSignal is not null)
                    {
                        flushWaiters.Add(env.FlushSignal);
                    }

                    if (spansBatch.Count + metricsBatch.Count >= MaxBatchSize || flushWaiters.Count > 0 || DateTimeOffset.UtcNow >= batchDeadline)
                    {
                        break;
                    }
                }

                if (_jsonlSink is not null && (spansBatch.Count > 0 || metricsBatch.Count > 0))
                {
                    await _jsonlSink.WriteBatchAsync(spansBatch, metricsBatch).ConfigureAwait(false);
                }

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

    private static void EnqueueBounded<T>(ConcurrentQueue<T> queue, T item)
    {
        queue.Enqueue(item);
        while (queue.Count > MaxInMemoryRecords && queue.TryDequeue(out _)) { }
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

        protected override void OnEventWritten(EventWrittenEventArgs eventData) =>
            diagnostic($"OpenTelemetry exporter reported {eventData.EventName ?? eventData.EventId.ToString(CultureInfo.InvariantCulture)}.");
    }

    private sealed record TelemetryEnvelope(
        RecordedTelemetrySpan? Span, RecordedTelemetryMetric? Metric, TaskCompletionSource? FlushSignal);
}
