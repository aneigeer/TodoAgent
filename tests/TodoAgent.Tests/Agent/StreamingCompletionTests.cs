using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using TodoAgent.Agent.Llm;

namespace TodoAgent.Tests.Agent;

public sealed class StreamingCompletionTests
{
    [Fact]
    public async Task SseMidStreamTimeout_DoesNotRetryAndDuplicateEmittedOutput()
    {
        var attempts = 0;
        var handler = new TestHttpHandler((_, _) =>
        {
            attempts++;
            var stream = new PartialThenTimeoutStream("data: {\"model\":\"m\",\"choices\":[{\"delta\":{\"content\":\"PARTIAL\"}}]}\n\n");
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(stream),
            };
            resp.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream");
            return Task.FromResult(resp);
        });

        using var httpClient = new HttpClient(handler);
        var client = new OpenAiCompatibleLlmClient(
            httpClient,
            new LlmClientOptions("https://example.invalid/v1", "m", "k", TimeoutSeconds: 1, MaxTransientRetries: 2),
            delayAsync: (_, _) => Task.CompletedTask);

        var chunks = new List<string>();
        var request = new LlmCompletionRequest(
            [new LlmMessage(LlmRole.User, "hi")],
            [],
            OnStreamChunk: new SyncProgress(chunks.Add));

        await Assert.ThrowsAsync<TimeoutException>(() => client.CompleteAsync(request));
        Assert.Equal(1, attempts);
        Assert.Equal(["PARTIAL"], chunks);
    }

    [Fact]
    public async Task OpenAiCompatibleLlmClient_RetriesSingleAttemptTimeout_AndFallsBackStreamOptions_AndStreamsToolCalls()
    {
        // Timeout retry + stream_options 400 fallback + SSE streaming tool_calls assembly.
        var attempts = 0;
        var sawRequestWithoutStreamOptions = false;
        var handler = new TestHttpHandler(async (req, ct) =>
        {
            attempts++;
            var body = await req.Content!.ReadAsStringAsync(ct);

            if (attempts == 1)
            {
                // Simulate per-attempt timeout (TaskCanceledException while caller token isn't cancelled).
                throw new TaskCanceledException("Simulated single-attempt timeout");
            }

            if (attempts == 2)
            {
                Assert.Contains("stream_options", body);
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("""{"error":"unknown parameter: stream_options"}"""),
                };
            }

            sawRequestWithoutStreamOptions = !body.Contains("stream_options", StringComparison.Ordinal);
            const string sse =
                "data: {\"model\":\"deepseek-flash\",\"choices\":[{\"delta\":{\"reasoning_content\":\"think...\",\"tool_calls\":[{\"index\":0,\"id\":\"call_abc\",\"function\":{\"name\":\"search_\",\"arguments\":\"{\\\"query\\\":\\\"\"}}]}}]}\n\n" +
                "data: {\"model\":\"deepseek-flash\",\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"name\":\"tasks\",\"arguments\":\"SQLite\\\"}\"}}]},\"finish_reason\":\"tool_calls\"}]}\n\n" +
                "data: [DONE]\n\n";

            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
            };
            return resp;
        });

        using var httpClient = new HttpClient(handler);
        var client = new OpenAiCompatibleLlmClient(
            httpClient,
            new LlmClientOptions("https://example.invalid/v1", "deepseek-flash", "k", TimeoutSeconds: 5, MaxTransientRetries: 2),
            delayAsync: (_, _) => Task.CompletedTask);

        var streamedChunks = new List<string>();
        var request = new LlmCompletionRequest(
            Messages: [new LlmMessage(LlmRole.User, "find sqlite")],
            Tools: [new LlmToolDefinition("search_tasks", "search", "{\"type\":\"object\"}")],
            OnStreamChunk: new SyncProgress(s => streamedChunks.Add(s)));

        var result = await client.CompleteAsync(request);

        Assert.Equal(3, attempts);
        Assert.True(sawRequestWithoutStreamOptions);
        Assert.Equal("think...", result.ReasoningContent);
        Assert.Single(result.ToolCalls);
        Assert.Equal("call_abc", result.ToolCalls[0].Id);
        Assert.Equal("search_tasks", result.ToolCalls[0].Name);
        Assert.Equal("{\"query\":\"SQLite\"}", result.ToolCalls[0].ArgumentsJson);
    }

    [Fact]
    public async Task IncompleteStreamCannotReturnAPlanOrRetryAlreadyDisplayedText()
    {
        var requests = 0;
        using var http = new HttpClient(new TestHttpHandler((_, _) =>
        {
            requests++;
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            response.Content = new StringContent(
                "data: {\"choices\":[{\"delta\":{\"content\":\"partial\"}}]}\n\n",
                Encoding.UTF8, new MediaTypeHeaderValue("text/event-stream"));
            return Task.FromResult(response);
        }));
        var client = new OpenAiCompatibleLlmClient(http, new LlmClientOptions("https://chat.invalid", "test", ""),
            delayAsync: (_, _) => Task.CompletedTask);
        await Assert.ThrowsAsync<IOException>(() => client.CompleteAsync(
            new LlmCompletionRequest([new LlmMessage(LlmRole.User, "安排待办")], [],
                OnStreamChunk: new Progress<string>(_ => { }))));
        Assert.Equal(1, requests);
    }

    private sealed class PartialThenTimeoutStream(string firstChunk) : Stream
    {
        private readonly byte[] _chunk = Encoding.UTF8.GetBytes(firstChunk);
        private bool _sentFirst;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => 0;
        public override long Position { get; set; }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_sentFirst)
            {
                _sentFirst = true;
                _chunk.CopyTo(buffer);
                return _chunk.Length;
            }

            await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
            return 0;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
