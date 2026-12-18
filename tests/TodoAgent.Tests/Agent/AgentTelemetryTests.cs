using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using TodoAgent.Agent.Observability;

namespace TodoAgent.Tests.Agent;

public sealed class AgentTelemetryTests
{
    [Fact]
    public async Task AgentTelemetryExporter_BatchesBothOtlpTracesAndMetrics()
    {
        var receivedPaths = new ConcurrentBag<string>();
        var handler = new OtlpHandler(receivedPaths);

        using var httpClient = new HttpClient(handler);
        await using var exporter = new AgentTelemetryExporter(
            otlpEndpoint: "https://otel.example.invalid",
            otlpHttpClient: httpClient);

        using (var span = AgentTelemetry.ActivitySource.StartActivity("gen_ai.test"))
        {
            span?.SetTag("gen_ai.request.model", "deepseek-flash");
            span?.SetStatus(ActivityStatusCode.Error, "simulated");
        }

        AgentTelemetry.LlmTokensTotal.Add(42, new KeyValuePair<string, object?>("gen_ai.request.model", "deepseek-flash"));
        await exporter.FlushAsync();

        Assert.Contains("/v1/traces", receivedPaths);
        Assert.Contains("/v1/metrics", receivedPaths);
    }

    [Fact]
    public async Task AgentTelemetryExporter_RecordsRealNonNullActivitiesAndMetricsToJsonl()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"todoagent-otel-{Guid.NewGuid():N}");
        try
        {
            string jsonlPath;
            await using (var exporter = new AgentTelemetryExporter(jsonlDirectory: tempDir))
            {
                using (var activity = AgentTelemetry.ActivitySource.StartActivity("agent.test.span"))
                {
                    Assert.NotNull(activity);
                    activity!.SetTag("test.key", "ok");
                }

                AgentTelemetry.LlmRequestsTotal.Add(1, new KeyValuePair<string, object?>("model", "unit-test"));
                await exporter.FlushAsync();

                Assert.Contains(exporter.RecentSpans, s => s.Name == "agent.test.span");
                Assert.Contains(exporter.RecentMetrics, m => m.InstrumentName == "todoagent.llm.requests");
                Assert.NotNull(exporter.JsonlFilePath);
                jsonlPath = exporter.JsonlFilePath!;
            }

            Assert.True(File.Exists(jsonlPath));
            var lines = File.ReadAllLines(jsonlPath);
            Assert.True(lines.Length >= 2);
            foreach (var line in lines)
            {
                using var doc = JsonDocument.Parse(line);
                Assert.Equal(AgentTelemetry.SourceName, doc.RootElement.GetProperty("service").GetString());
            }
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private sealed class OtlpHandler(ConcurrentBag<string> paths) : HttpMessageHandler
    {
        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            paths.Add(request.RequestUri!.AbsolutePath);
            Assert.Equal("application/x-protobuf", request.Content!.Headers.ContentType!.MediaType);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(Send(request, cancellationToken));
    }
}
