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

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request);
    }
}
