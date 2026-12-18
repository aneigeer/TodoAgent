using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace TodoAgent.Agent.Llm;

/// <summary>
/// OpenAI-compatible Chat Completions HTTP client supporting OpenAI, DeepSeek, Qwen, and Ollama.
/// Handles jittered retries on transient failures, response-format fallback (json_schema -> json_object -> plain text),
/// reasoning_content round-tripping, and SSE streaming for text and tool calls.
/// </summary>
public sealed class OpenAiCompatibleLlmClient : ILlmClient
{
    private static readonly TimeSpan BaseRetryDelay = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(10);

    private readonly HttpClient _httpClient;
    private readonly LlmClientOptions _options;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly Func<double> _jitterFactorProvider;

    public OpenAiCompatibleLlmClient(
        HttpClient httpClient,
        LlmClientOptions options,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null,
        Func<double>? jitterFactorProvider = null)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(options);

        _httpClient = httpClient;
        _options = options;
        _delayAsync = delayAsync ?? Task.Delay;
        _jitterFactorProvider = jitterFactorProvider ?? (() => 0.75 + (Random.Shared.NextDouble() * 0.5));
    }

    public string ModeName => "API (OpenAI-Compatible)";

    public string ModelName => _options.Model;

    public async Task<LlmCompletionResponse> CompleteAsync(
        LlmCompletionRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var endpoint = BuildEndpoint(_options.BaseUrl);
        var maxRetries = Math.Clamp(_options.MaxTransientRetries, 0, 5);
        var formatMode = ResolveInitialFormatMode(request);
        var useStreaming = request.OnStreamChunk is not null;
        var useStreamOptions = useStreaming;
        var retriedWithoutStreamOptions = false;

        for (var attempt = 0; ; attempt++)
        {
            using var httpRequest = BuildHttpRequest(endpoint, request, formatMode, useStreaming, useStreamOptions);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(_options.TimeoutSeconds, 1, 180)));

            HttpResponseMessage response;
            try
            {
                var completionOption = useStreaming
                    ? HttpCompletionOption.ResponseHeadersRead
                    : HttpCompletionOption.ResponseContentRead;
                response = await _httpClient.SendAsync(httpRequest, completionOption, timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                if (await TryDelayRetryAsync(attempt, maxRetries, null, cancellationToken).ConfigureAwait(false))
                {
                    continue;
                }

                throw new TimeoutException($"LLM request timed out after {_options.TimeoutSeconds}s.");
            }
            catch (Exception ex) when (IsTransientNetworkException(ex))
            {
                if (await TryDelayRetryAsync(attempt, maxRetries, null, cancellationToken).ConfigureAwait(false))
                {
                    continue;
                }

                throw;
            }

            using (response)
            {
                if (response.IsSuccessStatusCode)
                {
                    if (useStreaming && IsEventStreamResponse(response))
                    {
                        var emittedAnyChunk = false;
                        try
                        {
                            return await OpenAiChatProtocol.ParseSseStreamAsync(
                                response, _options.Model, request.OnStreamChunk!,
                                () => emittedAnyChunk = true, timeoutCts.Token, cancellationToken).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (!emittedAnyChunk && !cancellationToken.IsCancellationRequested
                            && (ex is TimeoutException || IsTransientNetworkException(ex)))
                        {
                            // Retry only while no partial text has been emitted to subscribers.
                            if (await TryDelayRetryAsync(attempt, maxRetries, null, cancellationToken).ConfigureAwait(false))
                            {
                                continue;
                            }

                            throw;
                        }
                    }

                    var (okRead, okBody) = await TryReadBodyAsync(response, timeoutCts.Token, cancellationToken).ConfigureAwait(false);
                    if (!okRead)
                    {
                        if (await TryDelayRetryAsync(attempt, maxRetries, null, cancellationToken).ConfigureAwait(false))
                        {
                            continue;
                        }

                        throw new TimeoutException($"LLM response body timed out after {_options.TimeoutSeconds}s.");
                    }

                    var parsed = OpenAiChatProtocol.ParseResponse(okBody, _options.Model);
                    if (request.OnStreamChunk is not null && !string.IsNullOrEmpty(parsed.Content))
                    {
                        request.OnStreamChunk.Report(parsed.Content);
                    }

                    return parsed;
                }

                var (errRead, errorBody) = await TryReadBodyAsync(response, timeoutCts.Token, cancellationToken).ConfigureAwait(false);
                if (!errRead)
                {
                    if (await TryDelayRetryAsync(attempt, maxRetries, null, cancellationToken).ConfigureAwait(false))
                    {
                        continue;
                    }

                    throw new TimeoutException($"LLM error response timed out after {_options.TimeoutSeconds}s.");
                }

                if (TryDowngradeOnBadRequest(response.StatusCode, errorBody, request,
                    ref useStreamOptions, ref retriedWithoutStreamOptions, ref formatMode))
                {
                    attempt--;
                    continue;
                }

                if (IsTransientStatusCode(response.StatusCode)
                    && await TryDelayRetryAsync(attempt, maxRetries, response.Headers.RetryAfter, cancellationToken).ConfigureAwait(false))
                {
                    continue;
                }

                var snippet = errorBody.Length > 300 ? errorBody[..300] + "..." : errorBody;
                throw new HttpRequestException(
                    $"LLM API returned HTTP {(int)response.StatusCode} ({response.ReasonPhrase}): {snippet}",
                    inner: null,
                    statusCode: response.StatusCode);
            }
        }
    }

    private ChatResponseFormatMode ResolveInitialFormatMode(LlmCompletionRequest request)
    {
        if (request.Tools.Count > 0)
        {
            return ChatResponseFormatMode.None;
        }

        var mode = !string.IsNullOrWhiteSpace(request.ResponseJsonSchema)
            ? ChatResponseFormatMode.JsonSchema
            : request.ResponseFormatJsonObject
                ? ChatResponseFormatMode.JsonObject
                : ChatResponseFormatMode.None;

        return IsDeepSeekEndpoint && mode == ChatResponseFormatMode.JsonSchema
            ? ChatResponseFormatMode.JsonObject
            : mode;
    }

    private HttpRequestMessage BuildHttpRequest(
        Uri endpoint,
        LlmCompletionRequest request,
        ChatResponseFormatMode formatMode,
        bool useStreaming,
        bool useStreamOptions)
    {
        var payload = OpenAiChatProtocol.BuildPayload(_options, request, formatMode, useStreaming, useStreamOptions);
        var httpRequest = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
        };

        if (!string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.ApiKey.Trim());
        }

        if (useStreaming)
        {
            httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        }

        return httpRequest;
    }

    private static bool TryDowngradeOnBadRequest(
        HttpStatusCode statusCode,
        string errorBody,
        LlmCompletionRequest request,
        ref bool useStreamOptions,
        ref bool retriedWithoutStreamOptions,
        ref ChatResponseFormatMode formatMode)
    {
        if (statusCode != HttpStatusCode.BadRequest)
        {
            return false;
        }

        if (useStreamOptions && !retriedWithoutStreamOptions
            && (errorBody.Contains("stream_options", StringComparison.OrdinalIgnoreCase)
                || errorBody.Contains("include_usage", StringComparison.OrdinalIgnoreCase)))
        {
            useStreamOptions = false;
            retriedWithoutStreamOptions = true;
            return true;
        }

        if (formatMode == ChatResponseFormatMode.JsonSchema
            && (errorBody.Contains("json_schema", StringComparison.OrdinalIgnoreCase)
                || errorBody.Contains("response_format", StringComparison.OrdinalIgnoreCase)
                || errorBody.Contains("schema", StringComparison.OrdinalIgnoreCase)))
        {
            formatMode = request.ResponseFormatJsonObject ? ChatResponseFormatMode.JsonObject : ChatResponseFormatMode.None;
            return true;
        }

        if (formatMode == ChatResponseFormatMode.JsonObject
            && errorBody.Contains("response_format", StringComparison.OrdinalIgnoreCase))
        {
            formatMode = ChatResponseFormatMode.None;
            return true;
        }

        return false;
    }

    private async Task<bool> TryDelayRetryAsync(
        int attempt, int maxRetries, RetryConditionHeaderValue? retryAfter, CancellationToken cancellationToken)
    {
        if (attempt >= maxRetries)
        {
            return false;
        }

        await _delayAsync(ComputeRetryDelay(retryAfter, attempt), cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static async Task<(bool Succeeded, string Body)> TryReadBodyAsync(
        HttpResponseMessage response, CancellationToken timeoutToken, CancellationToken callerToken)
    {
        try
        {
            return (true, await response.Content.ReadAsStringAsync(timeoutToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
        {
            return (false, string.Empty);
        }
    }

    private bool IsDeepSeekEndpoint =>
        Uri.TryCreate(_options.BaseUrl, UriKind.Absolute, out var uri)
        && string.Equals(uri.Host, "api.deepseek.com", StringComparison.OrdinalIgnoreCase);

    private static bool IsTransientNetworkException(Exception ex) =>
        ex is IOException
        || (ex is HttpRequestException hre && (hre.StatusCode is null || IsTransientStatusCode(hre.StatusCode.Value)));

    private static bool IsTransientStatusCode(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.TooManyRequests
            or HttpStatusCode.RequestTimeout
            or HttpStatusCode.InternalServerError
            or HttpStatusCode.BadGateway
            or HttpStatusCode.ServiceUnavailable
            or HttpStatusCode.GatewayTimeout;

    private static bool IsEventStreamResponse(HttpResponseMessage response) =>
        string.Equals(response.Content.Headers.ContentType?.MediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase);

    private TimeSpan ComputeRetryDelay(RetryConditionHeaderValue? retryAfter, int attempt)
    {
        if (retryAfter?.Delta is { } delta && delta > TimeSpan.Zero)
        {
            return delta <= MaxRetryDelay ? delta : MaxRetryDelay;
        }

        if (retryAfter?.Date is { } date)
        {
            var until = date - DateTimeOffset.UtcNow;
            if (until > TimeSpan.Zero)
            {
                return until <= MaxRetryDelay ? until : MaxRetryDelay;
            }
        }

        var jitter = Math.Clamp(_jitterFactorProvider(), 0.5, 1.5);
        var backoffMs = BaseRetryDelay.TotalMilliseconds * Math.Pow(2, attempt) * jitter;
        return TimeSpan.FromMilliseconds(Math.Min(backoffMs, MaxRetryDelay.TotalMilliseconds));
    }

    private static Uri BuildEndpoint(string baseUrl)
    {
        var trimmed = string.IsNullOrWhiteSpace(baseUrl)
            ? "https://api.openai.com/v1"
            : baseUrl.Trim().TrimEnd('/');

        var fullUrl = trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
            ? trimmed
            : $"{trimmed}/chat/completions";

        return new Uri(fullUrl, UriKind.Absolute);
    }
}
