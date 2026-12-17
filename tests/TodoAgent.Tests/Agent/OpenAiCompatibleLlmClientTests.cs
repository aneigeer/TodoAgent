using System.Net;
using System.Text;
using TodoAgent.Agent.Llm;

namespace TodoAgent.Tests.Agent;

public sealed class OpenAiCompatibleLlmClientTests
{
    [Fact]
    public async Task CompleteAsync_ShouldRetryTransient429And503WithBackoff()
    {
        var attempts = 0;
        var recordedDelays = new List<TimeSpan>();

        using var handler = new StubHttpMessageHandler(_ =>
        {
            attempts++;
            if (attempts == 1)
            {
                var resp429 = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent("""{"error":"rate limit"}""", Encoding.UTF8, "application/json"),
                };
                resp429.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(2));
                return Task.FromResult(resp429);
            }

            if (attempts == 2)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                {
                    Content = new StringContent("gateway unavailable", Encoding.UTF8, "text/plain"),
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"model":"gpt-4o-mini","choices":[{"message":{"role":"assistant","content":"{\"ok\":true}"}}]}""",
                    Encoding.UTF8,
                    "application/json"),
            });
        });

        using var httpClient = new HttpClient(handler);
        var client = new OpenAiCompatibleLlmClient(
            httpClient,
            new LlmClientOptions("https://api.example.com/v1", "gpt-4o-mini", "sk-test", MaxTransientRetries: 2),
            delayAsync: (delay, _) =>
            {
                recordedDelays.Add(delay);
                return Task.CompletedTask;
            });

        var result = await client.CompleteAsync(new LlmCompletionRequest(
            [new(LlmRole.User, "Return JSON")],
            Tools: [],
            ResponseFormatJsonObject: true));

        Assert.Equal(3, attempts);
        Assert.Equal(2, recordedDelays.Count);
        Assert.Equal(TimeSpan.FromSeconds(2), recordedDelays[0]);
        Assert.Equal("""{"ok":true}""", result.Content);
    }

    [Fact]
    public async Task CompleteAsync_ShouldSendResponseFormatWhenNoTools_AndDowngradeIfGatewayRejectsWith400()
    {
        var capturedBodies = new List<string>();
        using var handler = new StubHttpMessageHandler(async req =>
        {
            var body = await req.Content!.ReadAsStringAsync();
            capturedBodies.Add(body);
            if (capturedBodies.Count == 1)
            {
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("""{"error":"response_format is not supported by this model"}""", Encoding.UTF8, "application/json"),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"model":"local-model","choices":[{"message":{"role":"assistant","content":"{\"summary\":\"ok\",\"actions\":[]}"}}]}""",
                    Encoding.UTF8,
                    "application/json"),
            };
        });

        using var httpClient = new HttpClient(handler);
        var client = new OpenAiCompatibleLlmClient(
            httpClient,
            new LlmClientOptions("http://localhost:11434/v1", "local-model", string.Empty),
            delayAsync: (_, _) => Task.CompletedTask);

        var response = await client.CompleteAsync(new LlmCompletionRequest(
            [new(LlmRole.User, "Plan")],
            Tools: [],
            ResponseFormatJsonObject: true));

        Assert.Equal(2, capturedBodies.Count);
        Assert.Contains("\"response_format\"", capturedBodies[0], StringComparison.Ordinal);
        Assert.DoesNotContain("\"response_format\"", capturedBodies[1], StringComparison.Ordinal);
        Assert.Contains("\"summary\":\"ok\"", response.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CompleteAsync_ShouldRejectTruncatedFinishReasonAndMissingMessageSafely()
    {
        using var lengthHandler = new StubHttpMessageHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{"model":"gpt-4o-mini","choices":[{"finish_reason":"length","message":{"role":"assistant","content":"{\"partial"}}]}""",
                Encoding.UTF8,
                "application/json"),
        }));
        using var http1 = new HttpClient(lengthHandler);
        var client1 = new OpenAiCompatibleLlmClient(http1, new LlmClientOptions("https://api.example.com/v1", "gpt-4o-mini", "sk"));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client1.CompleteAsync(new LlmCompletionRequest([new(LlmRole.User, "hi")], [])));

        using var badShapeHandler = new StubHttpMessageHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"model":"gpt-4o-mini","choices":[{}]}""", Encoding.UTF8, "application/json"),
        }));
        using var http2 = new HttpClient(badShapeHandler);
        var client2 = new OpenAiCompatibleLlmClient(http2, new LlmClientOptions("https://api.example.com/v1", "gpt-4o-mini", "sk"));
        // Must throw JsonException (never KeyNotFoundException).
        await Assert.ThrowsAsync<System.Text.Json.JsonException>(() =>
            client2.CompleteAsync(new LlmCompletionRequest([new(LlmRole.User, "hi")], [])));
    }

    [Fact]
    public async Task CompleteAsync_WithOnStreamChunk_ShouldParseSseEventsIncrementally()
    {
        var ssePayload =
            "data: {\"model\":\"gpt-4o-mini\",\"choices\":[{\"delta\":{\"content\":\"{\\\"summary\\\":\\\"\"}}]}\n\n" +
            "data: {\"model\":\"gpt-4o-mini\",\"choices\":[{\"delta\":{\"content\":\"ok\\\",\\\"actions\\\":[]}\"},\"finish_reason\":\"stop\"}]}\n\n" +
            "data: [DONE]\n\n";

        using var handler = new StubHttpMessageHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(ssePayload, Encoding.UTF8, "text/event-stream"),
        }));
        using var http = new HttpClient(handler);
        var client = new OpenAiCompatibleLlmClient(http, new LlmClientOptions("https://api.example.com/v1", "gpt-4o-mini", "sk"));

        var chunks = new List<string>();
        var progress = new SyncProgress(c => chunks.Add(c));
        var result = await client.CompleteAsync(new LlmCompletionRequest(
            [new(LlmRole.User, "stream")],
            Tools: [],
            OnStreamChunk: progress));

        Assert.Equal(2, chunks.Count);
        Assert.Equal("""{"summary":"ok","actions":[]}""", result.Content);
        Assert.Equal("stop", result.FinishReason);
    }

    private sealed class SyncProgress(Action<string> callback) : IProgress<string>
    {
        public void Report(string value) => callback(value);
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request);
    }
}
