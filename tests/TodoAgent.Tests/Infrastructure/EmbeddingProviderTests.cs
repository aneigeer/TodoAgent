using System.Net;
using System.Text;
using System.Text.Json;
using TodoAgent.Domain.Search;
using TodoAgent.Infrastructure.Search;

namespace TodoAgent.Tests.Infrastructure;

public sealed class EmbeddingProviderTests
{
    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task OpenAiCompatibleEmbeddingProvider_DoesNotRetryNonTransient4xxErrors(HttpStatusCode status)
    {
        var callCount = 0;
        var handler = new TestHttpHandler((_, _) =>
        {
            callCount++;
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent("""{"error":"auth or bad request"}"""),
            });
        });

        using var httpClient = new HttpClient(handler);
        var provider = new OpenAiCompatibleEmbeddingProvider(httpClient, "https://example.invalid/v1", "text-embedding-3-small", "bad-key");

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => provider.EmbedAsync("hello"));
        Assert.Equal(status, ex.StatusCode);
        Assert.Equal(1, callCount);
    }

    [Fact]
    public async Task OpenAiCompatibleEmbeddingProvider_BatchesRequests_HandlesOutOfOrderIndex_AndRetries503()
    {
        var callCount = 0;
        var handler = new TestHttpHandler((req, _) =>
        {
            callCount++;
            if (callCount == 1)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                {
                    Content = new StringContent("temporary overload"),
                });
            }

            // Return vectors intentionally out of index order to verify index alignment.
            const string json = """
                {
                  "data": [
                    { "index": 1, "embedding": [0.0, 3.0, 4.0] },
                    { "index": 0, "embedding": [3.0, 4.0, 0.0] }
                  ]
                }
                """;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            });
        });

        using var httpClient = new HttpClient(handler);
        var provider = new OpenAiCompatibleEmbeddingProvider(
            httpClient,
            baseUrl: "https://example.invalid/v1",
            modelName: "text-embedding-3-small",
            apiKey: "test-key",
            dimensions: 3);

        var vectors = await provider.EmbedBatchAsync(["alpha", "beta"]);

        Assert.Equal(2, callCount); // 1 failed + 1 batched retry (NOT N+1 serial calls)
        Assert.Equal(2, vectors.Count);
        Assert.InRange(vectors[0][0], 0.59f, 0.61f); // 3/5 normalized
        Assert.InRange(vectors[1][1], 0.59f, 0.61f); // 3/5 normalized
    }
}
