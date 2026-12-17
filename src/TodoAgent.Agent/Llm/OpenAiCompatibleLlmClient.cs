using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TodoAgent.Agent.Llm;

/// <summary>
/// Standard OpenAI-compatible Chat Completions HTTP client supporting OpenAI, DeepSeek, Qwen, and Ollama.
/// </summary>
public sealed class OpenAiCompatibleLlmClient : ILlmClient
{
    private static readonly TimeSpan BaseRetryDelay = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(10);

    private readonly HttpClient _httpClient;
    private readonly LlmClientOptions _options;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;

    public OpenAiCompatibleLlmClient(
        HttpClient httpClient,
        LlmClientOptions options,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(options);

        _httpClient = httpClient;
        _options = options;
        _delayAsync = delayAsync ?? Task.Delay;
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
        var useJsonResponseFormat = request.ResponseFormatJsonObject && request.Tools.Count == 0;
        var retriedWithoutResponseFormat = false;

        for (var attempt = 0; ; attempt++)
        {
            var payload = BuildPayload(request, useJsonResponseFormat);
            using var httpRequest = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
            };

            if (!string.IsNullOrWhiteSpace(_options.ApiKey))
            {
                httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.ApiKey.Trim());
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(_options.TimeoutSeconds, 5, 180)));

            HttpResponseMessage response;
            try
            {
                response = await _httpClient.SendAsync(httpRequest, timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"LLM request timed out after {_options.TimeoutSeconds}s.");
            }

            using (response)
            {
                string body;
                try
                {
                    body = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new TimeoutException($"LLM response body timed out after {_options.TimeoutSeconds}s.");
                }

                if (response.IsSuccessStatusCode)
                {
                    return ParseResponse(body, _options.Model);
                }

                // Gracefully downgrade if a third-party OpenAI-compatible gateway rejects response_format.
                if (useJsonResponseFormat
                    && !retriedWithoutResponseFormat
                    && response.StatusCode == HttpStatusCode.BadRequest
                    && body.Contains("response_format", StringComparison.OrdinalIgnoreCase))
                {
                    useJsonResponseFormat = false;
                    retriedWithoutResponseFormat = true;
                    attempt--;
                    continue;
                }

                if (attempt < maxRetries && IsTransientStatusCode(response.StatusCode))
                {
                    var delay = ComputeRetryDelay(response.Headers.RetryAfter, attempt);
                    await _delayAsync(delay, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                var snippet = body.Length > 300 ? body[..300] + "..." : body;
                throw new HttpRequestException(
                    $"LLM API returned HTTP {(int)response.StatusCode} ({response.ReasonPhrase}): {snippet}",
                    inner: null,
                    statusCode: response.StatusCode);
            }
        }
    }

    private static bool IsTransientStatusCode(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.TooManyRequests
            or HttpStatusCode.RequestTimeout
            or HttpStatusCode.InternalServerError
            or HttpStatusCode.BadGateway
            or HttpStatusCode.ServiceUnavailable
            or HttpStatusCode.GatewayTimeout;

    private static TimeSpan ComputeRetryDelay(RetryConditionHeaderValue? retryAfter, int attempt)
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

        var backoffMs = BaseRetryDelay.TotalMilliseconds * Math.Pow(2, attempt);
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

    private JsonObject BuildPayload(LlmCompletionRequest request, bool useJsonResponseFormat)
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

        var root = new JsonObject
        {
            ["model"] = _options.Model,
            ["temperature"] = request.Temperature,
            ["messages"] = messagesArray,
        };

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
        else if (useJsonResponseFormat)
        {
            root["response_format"] = new JsonObject
            {
                ["type"] = "json_object",
            };
        }

        return root;
    }

    private static LlmCompletionResponse ParseResponse(string body, string fallbackModel)
    {
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;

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

        if (!root.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
        {
            throw new JsonException("LLM response contained no choices.");
        }

        var messageEl = choices[0].GetProperty("message");
        string? content = null;
        if (messageEl.TryGetProperty("content", out var contentEl) && contentEl.ValueKind == JsonValueKind.String)
        {
            content = contentEl.GetString();
        }

        var toolCalls = new List<LlmToolCall>();
        if (messageEl.TryGetProperty("tool_calls", out var toolCallsEl) && toolCallsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var tc in toolCallsEl.EnumerateArray())
            {
                var id = tc.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? Guid.NewGuid().ToString("N") : Guid.NewGuid().ToString("N");
                var fn = tc.GetProperty("function");
                var name = fn.GetProperty("name").GetString() ?? string.Empty;
                var args = fn.TryGetProperty("arguments", out var argsEl) && argsEl.ValueKind == JsonValueKind.String
                    ? argsEl.GetString() ?? "{}"
                    : "{}";
                toolCalls.Add(new LlmToolCall(id, name, args));
            }
        }

        return new LlmCompletionResponse(content, toolCalls, model, usage);
    }
}
