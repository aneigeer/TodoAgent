using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using TodoAgent.Agent.Tools;
using TodoAgent.Agent.Validation;

namespace TodoAgent.McpServer;

/// <summary>
/// Headless Model Context Protocol (MCP) JSON-RPC 2.0 server over stdio with bounded concurrent dispatch,
/// initialize handshake tracking, and <c>notifications/cancelled</c> request cancellation.
/// </summary>
public sealed class McpStdioServer : IDisposable
{
    public const string ProtocolVersion = "2024-11-05";
    private const int DefaultMaxConcurrentRequests = 8;
    private static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(30);

    private readonly McpCapabilities _capabilities;
    private readonly TextWriter _errorLog;
    private readonly TimeSpan _requestTimeout;
    private readonly bool _requireInitializeHandshake;
    private readonly int _maxConcurrentRequests;
    private readonly SemaphoreSlim _stdoutGate = new(1, 1);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _inFlightRequests = new(StringComparer.Ordinal);
    private volatile bool _isInitialized;

    public McpStdioServer(
        TodoReadTools readTools,
        ActionPlanValidator validator,
        TextWriter? errorLog = null,
        TimeSpan? requestTimeout = null,
        bool requireInitializeHandshake = false,
        int maxConcurrentRequests = DefaultMaxConcurrentRequests)
    {
        ArgumentNullException.ThrowIfNull(readTools);
        ArgumentNullException.ThrowIfNull(validator);
        _capabilities = new McpCapabilities(readTools, validator);
        _errorLog = errorLog ?? TextWriter.Null;
        _requestTimeout = requestTimeout is { } t && t > TimeSpan.Zero ? t : DefaultRequestTimeout;
        _requireInitializeHandshake = requireInitializeHandshake;
        _maxConcurrentRequests = Math.Clamp(maxConcurrentRequests, 1, 64);
    }

    public async Task RunAsync(TextReader input, TextWriter output, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);

        using var concurrencyGate = new SemaphoreSlim(_maxConcurrentRequests, _maxConcurrentRequests);
        var activeTasks = new HashSet<Task>();
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var line = await input.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                JsonDocument document;
                try
                {
                    document = JsonDocument.Parse(line.TrimStart('\uFEFF'));
                }
                catch (JsonException)
                {
                    await WriteResponseAsync(output, BuildError(null, -32700, "Malformed JSON request."), cancellationToken)
                        .ConfigureAwait(false);
                    continue;
                }

                if (IsInlineControlMessage(document.RootElement))
                {
                    await ProcessFrameAsync(document, output, null, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                try
                {
                    await concurrencyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    document.Dispose();
                    throw;
                }

                activeTasks.RemoveWhere(static task => task.IsCompleted);
                activeTasks.Add(Task.Run(() => ProcessFrameAsync(document, output, concurrencyGate, cancellationToken)));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Drain active work before releasing resources.
        }
        finally
        {
            await Task.WhenAll(activeTasks).ConfigureAwait(false);
        }
    }

    public async Task<string?> HandleLineAsync(string rawJsonLine, CancellationToken cancellationToken = default)
    {
        try
        {
            using var document = JsonDocument.Parse(rawJsonLine.TrimStart('\uFEFF'));
            return await HandleRequestAsync(document.RootElement, cancellationToken).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return BuildError(null, -32700, "Malformed JSON request.");
        }
    }

    public void Dispose() => _stdoutGate.Dispose();

    private async Task ProcessFrameAsync(
        JsonDocument document, TextWriter output, SemaphoreSlim? concurrencyGate, CancellationToken cancellationToken)
    {
        using (document)
        {
            try
            {
                var response = await HandleRequestAsync(document.RootElement, cancellationToken).ConfigureAwait(false);
                if (response is not null)
                {
                    await WriteResponseAsync(output, response, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Server shutting down.
            }
            catch (Exception ex)
            {
                LogError($"Background stdio worker fault ({ex.GetType().Name}): {ex.Message}");
            }
            finally
            {
                concurrencyGate?.Release();
            }
        }
    }

    private async Task<string?> HandleRequestAsync(JsonElement root, CancellationToken cancellationToken)
    {
        JsonNode? idNode = null;
        string? requestKey = null;
        CancellationTokenSource? requestCts = null;
        var registered = false;

        try
        {
            if (root.ValueKind != JsonValueKind.Object)
            {
                return BuildError(null, -32600, "Invalid Request: root must be a JSON object.");
            }

            if (root.TryGetProperty("id", out var idEl) && idEl.ValueKind != JsonValueKind.Null)
            {
                idNode = JsonNode.Parse(idEl.GetRawText());
                requestKey = NormalizeRequestIdKey(idEl);
            }

            if (!root.TryGetProperty("jsonrpc", out var rpcEl)
                || rpcEl.ValueKind != JsonValueKind.String
                || !string.Equals(rpcEl.GetString(), "2.0", StringComparison.Ordinal))
            {
                return BuildError(idNode, -32600, "Invalid Request: 'jsonrpc' must be '2.0'.");
            }

            if (!root.TryGetProperty("method", out var methodEl) || methodEl.ValueKind != JsonValueKind.String)
            {
                return BuildError(idNode, -32600, "Invalid Request: missing 'method'.");
            }

            var method = methodEl.GetString() ?? string.Empty;
            var hasParams = root.TryGetProperty("params", out var paramsEl) && paramsEl.ValueKind == JsonValueKind.Object;

            if (method == "notifications/cancelled")
            {
                HandleCancelledNotification(hasParams ? paramsEl : default);
                return null;
            }

            if (method == "notifications/initialized")
            {
                _isInitialized = true;
                return null;
            }

            if (!root.TryGetProperty("id", out _))
            {
                return null;
            }

            if (method == "initialize")
            {
                _isInitialized = true;
                return BuildResult(idNode, new JsonObject
                {
                    ["protocolVersion"] = ProtocolVersion,
                    ["capabilities"] = new JsonObject
                    {
                        ["tools"] = new JsonObject { ["listChanged"] = false },
                        ["resources"] = new JsonObject { ["subscribe"] = false, ["listChanged"] = false },
                        ["prompts"] = new JsonObject { ["listChanged"] = false },
                    },
                    ["serverInfo"] = new JsonObject { ["name"] = "todoagent-mcp", ["version"] = "2.2.0" },
                });
            }

            if (method == "ping")
            {
                return BuildResult(idNode, new JsonObject
                {
                    ["status"] = "ok",
                    ["initialized"] = _isInitialized,
                    ["protocolVersion"] = ProtocolVersion,
                });
            }

            if (_requireInitializeHandshake && !_isInitialized)
            {
                return BuildError(idNode, -32002, "Server not initialized: call 'initialize' before invoking MCP methods.");
            }

            requestCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            requestCts.CancelAfter(_requestTimeout);
            if (requestKey is not null)
            {
                registered = _inFlightRequests.TryAdd(requestKey, requestCts);
                if (!registered)
                {
                    return BuildError(idNode, -32600, "Request ID is already in use.");
                }
            }

            return method switch
            {
                "tools/list" => BuildResult(idNode, _capabilities.BuildToolsList()),
                "tools/call" => hasParams
                    ? FormatOutcome(idNode, await _capabilities.HandleToolCallAsync(paramsEl, requestCts.Token).ConfigureAwait(false))
                    : BuildError(idNode, -32602, "Invalid params for tools/call."),
                "resources/list" => BuildResult(idNode, McpCapabilities.BuildResourcesList()),
                "resources/read" => hasParams
                    ? FormatOutcome(idNode, await _capabilities.HandleResourceReadAsync(paramsEl, requestCts.Token).ConfigureAwait(false))
                    : BuildError(idNode, -32602, "Invalid params for resources/read."),
                "prompts/list" => BuildResult(idNode, McpCapabilities.BuildPromptsList()),
                "prompts/get" => hasParams
                    ? FormatOutcome(idNode, McpCapabilities.HandlePromptGet(paramsEl))
                    : BuildError(idNode, -32602, "Invalid params for prompts/get."),
                _ => idNode is null ? null : BuildError(idNode, -32601, $"Method not found: {method}"),
            };
        }
        catch (JsonException ex)
        {
            return BuildError(idNode, -32700, $"Parse error: {ex.Message}");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return BuildError(idNode, -32800, "Request cancelled or timed out.");
        }
        catch (Exception ex)
        {
            LogError($"Unhandled MCP exception ({ex.GetType().Name}): {ex.Message}");
            return BuildError(idNode, -32603, $"Internal error: {ex.Message}");
        }
        finally
        {
            if (registered)
            {
                _inFlightRequests.TryRemove(requestKey!, out _);
            }

            requestCts?.Dispose();
        }
    }

    private void HandleCancelledNotification(JsonElement paramsEl)
    {
        if (paramsEl.ValueKind != JsonValueKind.Object || !paramsEl.TryGetProperty("requestId", out var ridEl))
        {
            return;
        }

        if (_inFlightRequests.TryGetValue(NormalizeRequestIdKey(ridEl), out var cts))
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { /* Already completed. */ }
        }
    }

    private async Task WriteResponseAsync(TextWriter output, string response, CancellationToken cancellationToken)
    {
        await _stdoutGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await output.WriteLineAsync(response.AsMemory(), cancellationToken).ConfigureAwait(false);
            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _stdoutGate.Release();
        }
    }

    private static bool IsInlineControlMessage(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object
        && root.TryGetProperty("method", out var method)
        && method.ValueKind == JsonValueKind.String
        && method.GetString() is "initialize" or "notifications/initialized" or "notifications/cancelled";

    private static string NormalizeRequestIdKey(JsonElement idEl) =>
        idEl.ValueKind == JsonValueKind.String ? "s:" + idEl.GetString() : "n:" + idEl.GetRawText();

    private void LogError(string message)
    {
        try
        {
            _errorLog.WriteLine($"[{DateTimeOffset.UtcNow:O}] [todoagent-mcp] {message}");
            _errorLog.Flush();
        }
        catch
        {
            // Never let stderr logging break request handling.
        }
    }

    private static string FormatOutcome(JsonNode? idNode, (JsonObject? Result, int? ErrorCode, string? ErrorMessage) outcome) =>
        outcome.Result is not null
            ? BuildResult(idNode, outcome.Result)
            : BuildError(idNode, outcome.ErrorCode ?? -32603, outcome.ErrorMessage ?? "Unknown error.");

    private static string BuildResult(JsonNode? idNode, JsonNode resultNode) =>
        new JsonObject { ["jsonrpc"] = "2.0", ["id"] = idNode?.DeepClone(), ["result"] = resultNode }.ToJsonString();

    private static string BuildError(JsonNode? idNode, int code, string message) =>
        new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = idNode?.DeepClone(),
            ["error"] = new JsonObject { ["code"] = code, ["message"] = message },
        }.ToJsonString();
}
