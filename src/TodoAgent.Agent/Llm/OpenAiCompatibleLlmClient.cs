using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TodoAgent.Agent.Llm;

/// <summary>
/// Production-hardened OpenAI-compatible Chat Completions HTTP client supporting OpenAI, DeepSeek, Qwen, and Ollama.
/// Supports jittered exponential backoff retries on 429/408/5xx, single-attempt timeouts, and transient I/O errors;
/// safe TryGetProperty JSON parsing; finish_reason checks; optional json_object response_format with 400 fallback;
/// stream_options 400 fallback; DeepSeek reasoning_content round-tripping; and Server-Sent Events (SSE) streaming
/// for both text responses and incremental tool_calls deltas.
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

    private enum ResponseFormatMode
    {
        None = 0,
        JsonObject = 1,
        JsonSchema = 2,
    }

    public async Task<LlmCompletionResponse> CompleteAsync(
        LlmCompletionRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var endpoint = BuildEndpoint(_options.BaseUrl);
        var maxRetries = Math.Clamp(_options.MaxTransientRetries, 0, 5);
        var formatMode = request.Tools.Count == 0
            ? !string.IsNullOrWhiteSpace(request.ResponseJsonSchema)
                ? ResponseFormatMode.JsonSchema
                : request.ResponseFormatJsonObject
                    ? ResponseFormatMode.JsonObject
                    : ResponseFormatMode.None
            : ResponseFormatMode.None;
        if (IsDeepSeekEndpoint && formatMode == ResponseFormatMode.JsonSchema)
        {
            formatMode = ResponseFormatMode.JsonObject;
        }

        var useStreaming = request.OnStreamChunk is not null;
        var useStreamOptions = useStreaming;
        var retriedWithoutStreamOptions = false;

        for (var attempt = 0; ; attempt++)
        {
            var payload = BuildPayload(request, formatMode, useStreaming, useStreamOptions);
            using var httpRequest = new HttpRequestMessage(HttpMethod.Post, endpoint)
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
                if (attempt < maxRetries)
                {
                    var delay = ComputeRetryDelay(retryAfter: null, attempt);
                    await _delayAsync(delay, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                throw new TimeoutException($"LLM request timed out after {_options.TimeoutSeconds}s.");
            }
            catch (Exception ex) when (attempt < maxRetries && IsTransientNetworkException(ex))
            {
                var delay = ComputeRetryDelay(retryAfter: null, attempt);
                await _delayAsync(delay, cancellationToken).ConfigureAwait(false);
                continue;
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
                            return await ParseSseStreamAsync(
                                response,
                                _options.Model,
                                request.OnStreamChunk!,
                                () => emittedAnyChunk = true,
                                timeoutCts.Token,
                                cancellationToken).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (!emittedAnyChunk && attempt < maxRetries
                            && !cancellationToken.IsCancellationRequested
                            && (ex is TimeoutException || IsTransientNetworkException(ex)))
                        {
                            // Safe to retry ONLY before any partial text has been emitted to the UI (prevents duplicate dirty output).
                            var delay = ComputeRetryDelay(retryAfter: null, attempt);
                            await _delayAsync(delay, cancellationToken).ConfigureAwait(false);
                            continue;
                        }
                    }

                    string okBody;
                    try
                    {
                        okBody = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        if (attempt < maxRetries)
                        {
                            var delay = ComputeRetryDelay(retryAfter: null, attempt);
                            await _delayAsync(delay, cancellationToken).ConfigureAwait(false);
                            continue;
                        }

                        throw new TimeoutException($"LLM response body timed out after {_options.TimeoutSeconds}s.");
                    }

                    var parsed = ParseResponse(okBody, _options.Model);
                    if (request.OnStreamChunk is not null && !string.IsNullOrEmpty(parsed.Content))
                    {
                        request.OnStreamChunk.Report(parsed.Content);
                    }

                    return parsed;
                }

                string errorBody;
                try
                {
                    errorBody = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    if (attempt < maxRetries)
                    {
                        var delay = ComputeRetryDelay(retryAfter: null, attempt);
                        await _delayAsync(delay, cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    throw new TimeoutException($"LLM error response timed out after {_options.TimeoutSeconds}s.");
                }

                // Gracefully downgrade if a third-party OpenAI-compatible gateway rejects stream_options.
                if (useStreamOptions
                    && !retriedWithoutStreamOptions
                    && response.StatusCode == HttpStatusCode.BadRequest
                    && (errorBody.Contains("stream_options", StringComparison.OrdinalIgnoreCase)
                        || errorBody.Contains("include_usage", StringComparison.OrdinalIgnoreCase)))
                {
                    useStreamOptions = false;
                    retriedWithoutStreamOptions = true;
                    attempt--;
                    continue;
                }

                // Cascade downgrade Structured Outputs on 400: json_schema -> json_object -> plain text.
                if (formatMode == ResponseFormatMode.JsonSchema
                    && response.StatusCode == HttpStatusCode.BadRequest
                    && (errorBody.Contains("json_schema", StringComparison.OrdinalIgnoreCase)
                        || errorBody.Contains("response_format", StringComparison.OrdinalIgnoreCase)
                        || errorBody.Contains("schema", StringComparison.OrdinalIgnoreCase)))
                {
                    formatMode = request.ResponseFormatJsonObject
                        ? ResponseFormatMode.JsonObject
                        : ResponseFormatMode.None;
                    attempt--;
                    continue;
                }

                if (formatMode == ResponseFormatMode.JsonObject
                    && response.StatusCode == HttpStatusCode.BadRequest
                    && errorBody.Contains("response_format", StringComparison.OrdinalIgnoreCase))
                {
                    formatMode = ResponseFormatMode.None;
                    attempt--;
                    continue;
                }

                if (attempt < maxRetries && IsTransientStatusCode(response.StatusCode))
                {
                    var delay = ComputeRetryDelay(response.Headers.RetryAfter, attempt);
                    await _delayAsync(delay, cancellationToken).ConfigureAwait(false);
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
        var clampedMs = Math.Min(backoffMs, MaxRetryDelay.TotalMilliseconds);
        return TimeSpan.FromMilliseconds(clampedMs);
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

    private JsonObject BuildPayload(
        LlmCompletionRequest request,
        ResponseFormatMode formatMode,
        bool useStreaming,
        bool useStreamOptions)
    {
        var messagesArray = new JsonArray();
        foreach (var message in request.Messages)
        {
            var node = new JsonObject
            {
                ["role"] = message.Role switch
                {
                    LlmRole.System => "system",
                    LlmRole.User => "user",
                    LlmRole.Assistant => "assistant",
                    LlmRole.Tool => "tool",
                    _ => "user",
                },
            };

            if (message.Content is not null)
            {
                node["content"] = message.Content;
            }
            else if (message.Role == LlmRole.Assistant)
            {
                node["content"] = null;
            }

            if (message.Role == LlmRole.Assistant && !string.IsNullOrEmpty(message.ReasoningContent))
            {
                node["reasoning_content"] = message.ReasoningContent;
            }

            if (message.ToolCalls is { Count: > 0 })
            {
                var toolCallsArray = new JsonArray();
                foreach (var call in message.ToolCalls)
                {
                    toolCallsArray.Add(new JsonObject
                    {
                        ["id"] = call.Id,
                        ["type"] = "function",
                        ["function"] = new JsonObject
                        {
                            ["name"] = call.Name,
                            ["arguments"] = call.ArgumentsJson,
                        },
                    });
                }

                node["tool_calls"] = toolCallsArray;
            }

            if (message.Role == LlmRole.Tool && !string.IsNullOrWhiteSpace(message.ToolCallId))
            {
                node["tool_call_id"] = message.ToolCallId;
                if (!string.IsNullOrWhiteSpace(message.ToolName))
                {
                    node["name"] = message.ToolName;
                }
            }

            messagesArray.Add(node);
        }

        var usesOpenAiReasoningModel = _options.Model.StartsWith("o1", StringComparison.OrdinalIgnoreCase)
            || _options.Model.StartsWith("o3", StringComparison.OrdinalIgnoreCase)
            || _options.Model.StartsWith("o4", StringComparison.OrdinalIgnoreCase)
            || _options.Model.StartsWith("gpt-5", StringComparison.OrdinalIgnoreCase);
        var outputLimit = Math.Max(1, Math.Min(_options.MaxOutputTokens, request.MaxOutputTokens ?? int.MaxValue));

        var root = new JsonObject
        {
            ["model"] = _options.Model,
            ["messages"] = messagesArray,
            [usesOpenAiReasoningModel ? "max_completion_tokens" : "max_tokens"] = outputLimit,
        };
        if (!usesOpenAiReasoningModel)
        {
            root["temperature"] = request.Temperature;
        }

        if (request.Tools.Count > 0)
        {
            var toolsArray = new JsonArray();
            foreach (var tool in request.Tools)
            {
                var parametersNode = JsonNode.Parse(tool.ParametersSchemaJson) ?? new JsonObject();
                toolsArray.Add(new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = tool.Name,
                        ["description"] = tool.Description,
                        ["parameters"] = parametersNode,
                    },
                });
            }

            root["tools"] = toolsArray;
            root["tool_choice"] = "auto";
        }
        else if (formatMode == ResponseFormatMode.JsonSchema && !string.IsNullOrWhiteSpace(request.ResponseJsonSchema))
        {
            var schemaNode = JsonNode.Parse(request.ResponseJsonSchema) ?? new JsonObject();
            root["response_format"] = new JsonObject
            {
                ["type"] = "json_schema",
                ["json_schema"] = new JsonObject
                {
                    ["name"] = string.IsNullOrWhiteSpace(request.ResponseSchemaName) ? "structured_output" : request.ResponseSchemaName,
                    ["strict"] = true,
                    ["schema"] = schemaNode,
                },
            };
        }
        else if (formatMode == ResponseFormatMode.JsonObject)
        {
            root["response_format"] = new JsonObject
            {
                ["type"] = "json_object",
            };
        }

        if (useStreaming)
        {
            root["stream"] = true;
            if (useStreamOptions)
            {
                root["stream_options"] = new JsonObject { ["include_usage"] = true };
            }
        }

        return root;
    }

    private static async Task<LlmCompletionResponse> ParseSseStreamAsync(
        HttpResponseMessage response,
        string fallbackModel,
        IProgress<string> onStreamChunk,
        Action markChunkEmitted,
        CancellationToken timeoutToken,
        CancellationToken callerToken)
    {
        var model = fallbackModel;
        string? finishReason = null;
        LlmUsage? usage = null;
        var contentBuilder = new StringBuilder();
        var reasoningBuilder = new StringBuilder();
        var toolAccumulators = new SortedDictionary<int, StreamToolCallAccumulator>();
        var receivedDone = false;

        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(timeoutToken).ConfigureAwait(false);
            using var reader = new StreamReader(stream, Encoding.UTF8);

            while (true)
            {
                var line = await reader.ReadLineAsync(timeoutToken).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                if (!line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var data = line["data:".Length..].Trim();
                if (data == "[DONE]")
                {
                    receivedDone = true;
                    break;
                }

                if (string.IsNullOrEmpty(data))
                {
                    continue;
                }

                using var doc = JsonDocument.Parse(data);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (root.TryGetProperty("model", out var modelEl) && modelEl.ValueKind == JsonValueKind.String)
                {
                    model = modelEl.GetString() ?? model;
                }

                if (root.TryGetProperty("usage", out var usageEl) && usageEl.ValueKind == JsonValueKind.Object)
                {
                    var pt = usageEl.TryGetProperty("prompt_tokens", out var ptEl) && ptEl.TryGetInt32(out var p) ? p : 0;
                    var ct = usageEl.TryGetProperty("completion_tokens", out var ctEl) && ctEl.TryGetInt32(out var c) ? c : 0;
                    usage = new LlmUsage(pt, ct, IsEstimated: false);
                }

                if (root.TryGetProperty("choices", out var choices)
                    && choices.ValueKind == JsonValueKind.Array
                    && choices.GetArrayLength() > 0)
                {
                    var first = choices[0];
                    if (first.TryGetProperty("finish_reason", out var frEl) && frEl.ValueKind == JsonValueKind.String)
                    {
                        finishReason = frEl.GetString();
                    }

                    if (first.TryGetProperty("delta", out var deltaEl) && deltaEl.ValueKind == JsonValueKind.Object)
                    {
                        if (deltaEl.TryGetProperty("content", out var chunkEl) && chunkEl.ValueKind == JsonValueKind.String)
                        {
                            var chunk = chunkEl.GetString();
                            if (!string.IsNullOrEmpty(chunk))
                            {
                                contentBuilder.Append(chunk);
                                markChunkEmitted();
                                onStreamChunk.Report(chunk);
                            }
                        }

                        if (deltaEl.TryGetProperty("reasoning_content", out var reasonEl) && reasonEl.ValueKind == JsonValueKind.String)
                        {
                            var rChunk = reasonEl.GetString();
                            if (!string.IsNullOrEmpty(rChunk))
                            {
                                reasoningBuilder.Append(rChunk);
                            }
                        }

                        if (deltaEl.TryGetProperty("tool_calls", out var tcArray) && tcArray.ValueKind == JsonValueKind.Array)
                        {
                            var fallbackIdx = 0;
                            foreach (var tcDelta in tcArray.EnumerateArray())
                            {
                                if (tcDelta.ValueKind != JsonValueKind.Object)
                                {
                                    continue;
                                }

                                var index = tcDelta.TryGetProperty("index", out var idxEl) && idxEl.TryGetInt32(out var parsedIdx)
                                    ? parsedIdx
                                    : fallbackIdx++;

                                if (!toolAccumulators.TryGetValue(index, out var acc))
                                {
                                    acc = new StreamToolCallAccumulator();
                                    toolAccumulators[index] = acc;
                                }

                                if (tcDelta.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String)
                                {
                                    var idPart = idEl.GetString();
                                    if (!string.IsNullOrEmpty(idPart))
                                    {
                                        acc.Id = idPart;
                                    }
                                }

                                if (tcDelta.TryGetProperty("function", out var fnEl) && fnEl.ValueKind == JsonValueKind.Object)
                                {
                                    if (fnEl.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String)
                                    {
                                        acc.Name.Append(nameEl.GetString());
                                    }

                                    if (fnEl.TryGetProperty("arguments", out var argsEl) && argsEl.ValueKind == JsonValueKind.String)
                                    {
                                        acc.Arguments.Append(argsEl.GetString());
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
        {
            throw new TimeoutException("LLM streaming response timed out.");
        }

        ValidateFinishReason(finishReason);
        if (!receivedDone && finishReason is not ("stop" or "tool_calls" or "function_call"))
        {
            throw new IOException("LLM stream ended before a completion signal was received.");
        }

        var toolCalls = new List<LlmToolCall>(toolAccumulators.Count);
        foreach (var (_, acc) in toolAccumulators)
        {
            var name = acc.Name.ToString();
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            var id = string.IsNullOrWhiteSpace(acc.Id) ? Guid.NewGuid().ToString("N") : acc.Id;
            var args = acc.Arguments.Length == 0 ? "{}" : acc.Arguments.ToString();
            toolCalls.Add(new LlmToolCall(id, name, args));
        }

        var reasoning = reasoningBuilder.Length > 0 ? reasoningBuilder.ToString() : null;
        return new LlmCompletionResponse(contentBuilder.ToString(), toolCalls, model, usage, finishReason, reasoning);
    }

    private static LlmCompletionResponse ParseResponse(string body, string fallbackModel)
    {
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("LLM response root must be a JSON object.");
        }

        var model = root.TryGetProperty("model", out var modelEl) && modelEl.ValueKind == JsonValueKind.String
            ? modelEl.GetString() ?? fallbackModel
            : fallbackModel;

        LlmUsage? usage = null;
        if (root.TryGetProperty("usage", out var usageEl) && usageEl.ValueKind == JsonValueKind.Object)
        {
            var promptTokens = usageEl.TryGetProperty("prompt_tokens", out var pt) && pt.TryGetInt32(out var p) ? p : 0;
            var completionTokens = usageEl.TryGetProperty("completion_tokens", out var ct) && ct.TryGetInt32(out var c) ? c : 0;
            usage = new LlmUsage(promptTokens, completionTokens, IsEstimated: false);
        }

        if (!root.TryGetProperty("choices", out var choices)
            || choices.ValueKind != JsonValueKind.Array
            || choices.GetArrayLength() == 0)
        {
            throw new JsonException("LLM response contained no choices.");
        }

        var firstChoice = choices[0];
        if (firstChoice.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("LLM response choice[0] must be a JSON object.");
        }

        string? finishReason = null;
        if (firstChoice.TryGetProperty("finish_reason", out var finishEl) && finishEl.ValueKind == JsonValueKind.String)
        {
            finishReason = finishEl.GetString();
        }

        ValidateFinishReason(finishReason);

        if (!firstChoice.TryGetProperty("message", out var messageEl) || messageEl.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("LLM response choice[0] is missing a valid 'message' object.");
        }

        string? content = null;
        if (messageEl.TryGetProperty("content", out var contentEl) && contentEl.ValueKind == JsonValueKind.String)
        {
            content = contentEl.GetString();
        }

        string? reasoningContent = null;
        if (messageEl.TryGetProperty("reasoning_content", out var reasoningEl) && reasoningEl.ValueKind == JsonValueKind.String)
        {
            reasoningContent = reasoningEl.GetString();
        }

        var toolCalls = new List<LlmToolCall>();
        if (messageEl.TryGetProperty("tool_calls", out var toolCallsEl) && toolCallsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var tc in toolCallsEl.EnumerateArray())
            {
                if (tc.ValueKind != JsonValueKind.Object)
                {
                    throw new JsonException("LLM tool_call entry must be a JSON object.");
                }

                var id = tc.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String
                    ? idEl.GetString() ?? Guid.NewGuid().ToString("N")
                    : Guid.NewGuid().ToString("N");

                if (!tc.TryGetProperty("function", out var fn) || fn.ValueKind != JsonValueKind.Object)
                {
                    throw new JsonException("LLM tool_call entry is missing a valid 'function' object.");
                }

                if (!fn.TryGetProperty("name", out var nameEl) || nameEl.ValueKind != JsonValueKind.String)
                {
                    throw new JsonException("LLM tool_call function is missing a valid 'name' string.");
                }

                var name = nameEl.GetString() ?? string.Empty;
                var args = fn.TryGetProperty("arguments", out var argsEl) && argsEl.ValueKind == JsonValueKind.String
                    ? argsEl.GetString() ?? "{}"
                    : "{}";
                toolCalls.Add(new LlmToolCall(id, name, args));
            }
        }

        return new LlmCompletionResponse(content, toolCalls, model, usage, finishReason, reasoningContent);
    }

    private static void ValidateFinishReason(string? finishReason)
    {
        if (string.Equals(finishReason, "length", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("LLM output was truncated because it reached the model token limit (finish_reason=length).");
        }

        if (string.Equals(finishReason, "content_filter", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("LLM output was blocked by provider content filter (finish_reason=content_filter).");
        }
    }

    private sealed class StreamToolCallAccumulator
    {
        public string? Id { get; set; }
        public StringBuilder Name { get; } = new();
        public StringBuilder Arguments { get; } = new();
    }
}
