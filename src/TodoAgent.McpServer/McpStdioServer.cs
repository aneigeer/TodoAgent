using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using TodoAgent.Agent.Llm;
using TodoAgent.Agent.Orchestration;
using TodoAgent.Agent.Tools;
using TodoAgent.Agent.Validation;

namespace TodoAgent.McpServer;

/// <summary>
/// Headless Model Context Protocol (MCP) JSON-RPC 2.0 server over stdio.
/// - Dispatches incoming requests concurrently (bounded semaphore + serialized stdout writer) so slow tool calls
///   never head-of-line block <c>ping</c> or fast queries.
/// - Tracks <c>initialize</c> handshake state, supports <c>notifications/cancelled</c> request cancellation,
///   and exposes MCP <c>tools/*</c>, <c>resources/*</c>, and <c>prompts/*</c> capabilities.
/// </summary>
public sealed class McpStdioServer : IDisposable
{
    public const string ProtocolVersion = "2024-11-05";
    private const int DefaultMaxConcurrentRequests = 8;
    private static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(30);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly TodoReadTools _readTools;
    private readonly ActionPlanValidator _validator;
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
        _readTools = readTools;
        _validator = validator;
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
            // Drain active work before releasing synchronization resources.
        }
        finally
        {
            await Task.WhenAll(activeTasks).ConfigureAwait(false);
        }
    }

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

    public async Task<string?> HandleLineAsync(string rawJsonLine, CancellationToken cancellationToken = default)
    {
        rawJsonLine = rawJsonLine.TrimStart('\uFEFF');
        try
        {
            using var document = JsonDocument.Parse(rawJsonLine);
            return await HandleRequestAsync(document.RootElement, cancellationToken).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return BuildError(null, -32700, "Malformed JSON request.");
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

            if (string.Equals(method, "notifications/cancelled", StringComparison.Ordinal))
            {
                HandleCancelledNotification(hasParams ? paramsEl : default);
                return null;
            }

            if (string.Equals(method, "notifications/initialized", StringComparison.Ordinal))
            {
                _isInitialized = true;
                return null;
            }

            if (!root.TryGetProperty("id", out _))
            {
                return null;
            }

            if (string.Equals(method, "initialize", StringComparison.Ordinal))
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
                    ["serverInfo"] = new JsonObject
                    {
                        ["name"] = "todoagent-mcp",
                        ["version"] = "2.2.0",
                    },
                });
            }

            if (string.Equals(method, "ping", StringComparison.Ordinal))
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
                "tools/list" => BuildToolsList(idNode),
                "tools/call" => hasParams
                    ? await HandleToolCallAsync(idNode, paramsEl, requestCts.Token).ConfigureAwait(false)
                    : BuildError(idNode, -32602, "Invalid params for tools/call."),
                "resources/list" => BuildResourcesList(idNode),
                "resources/read" => hasParams
                    ? await HandleResourceReadAsync(idNode, paramsEl, requestCts.Token).ConfigureAwait(false)
                    : BuildError(idNode, -32602, "Invalid params for resources/read."),
                "prompts/list" => BuildPromptsList(idNode),
                "prompts/get" => hasParams
                    ? HandlePromptGet(idNode, paramsEl)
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

        var key = NormalizeRequestIdKey(ridEl);
        if (_inFlightRequests.TryGetValue(key, out var cts))
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Request already completed.
            }
        }
    }

    private string BuildToolsList(JsonNode? idNode)
    {
        var toolsArray = new JsonArray();
        foreach (var def in _readTools.Definitions)
        {
            toolsArray.Add(new JsonObject
            {
                ["name"] = def.Name,
                ["description"] = def.Description,
                ["inputSchema"] = JsonNode.Parse(def.ParametersSchemaJson) ?? new JsonObject(),
            });
        }

        toolsArray.Add(new JsonObject
        {
            ["name"] = "validate_action_plan",
            ["description"] = "Validate a candidate JSON ActionPlan against TodoAgent's deterministic safety guardrail without mutating the database.",
            ["inputSchema"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["plan_json"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["description"] = "Raw JSON ActionPlan string to validate against live task IDs and domain rules.",
                    },
                },
                ["required"] = new JsonArray("plan_json"),
            },
        });

        return BuildResult(idNode, new JsonObject { ["tools"] = toolsArray });
    }

    private static string BuildResourcesList(JsonNode? idNode) =>
        BuildResult(idNode, new JsonObject
        {
            ["resources"] = new JsonArray
            {
                new JsonObject
                {
                    ["uri"] = "todoagent://tasks/summary",
                    ["name"] = "Workload Summary",
                    ["description"] = "Live JSON summary of active, overdue, due-today, and high-priority tasks.",
                    ["mimeType"] = "application/json",
                },
                new JsonObject
                {
                    ["uri"] = "todoagent://tasks/overdue",
                    ["name"] = "Overdue Tasks",
                    ["description"] = "Live JSON list of currently overdue active tasks.",
                    ["mimeType"] = "application/json",
                },
                new JsonObject
                {
                    ["uri"] = "todoagent://schemas/action-plan",
                    ["name"] = "ActionPlan JSON Schema",
                    ["description"] = "Versioned JSON Schema contract enforced by ActionPlanValidator.",
                    ["mimeType"] = "application/schema+json",
                },
            },
        });

    private async Task<string> HandleResourceReadAsync(
        JsonNode? idNode,
        JsonElement paramsEl,
        CancellationToken cancellationToken)
    {
        if (!paramsEl.TryGetProperty("uri", out var uriEl) || uriEl.ValueKind != JsonValueKind.String)
        {
            return BuildError(idNode, -32602, "Missing 'uri' in resources/read.");
        }

        var uri = uriEl.GetString() ?? string.Empty;
        string text;
        string mimeType = "application/json";

        switch (uri)
        {
            case "todoagent://tasks/summary":
            {
                var res = await _readTools
                    .ExecuteAsync(new LlmToolCall("res_summary", "get_workload_summary", "{}"), cancellationToken)
                    .ConfigureAwait(false);
                text = res.JsonPayload;
                break;
            }
            case "todoagent://tasks/overdue":
            {
                var res = await _readTools
                    .ExecuteAsync(new LlmToolCall("res_overdue", "list_overdue_tasks", """{"limit":25}"""), cancellationToken)
                    .ConfigureAwait(false);
                text = res.JsonPayload;
                break;
            }
            case "todoagent://schemas/action-plan":
            {
                text = PromptRegistry.ActionPlanJsonSchema;
                mimeType = "application/schema+json";
                break;
            }
            default:
                return BuildError(idNode, -32002, $"Resource not found: {uri}");
        }

        return BuildResult(idNode, new JsonObject
        {
            ["contents"] = new JsonArray
            {
                new JsonObject
                {
                    ["uri"] = uri,
                    ["mimeType"] = mimeType,
                    ["text"] = text,
                },
            },
        });
    }

    private static string BuildPromptsList(JsonNode? idNode) =>
        BuildResult(idNode, new JsonObject
        {
            ["prompts"] = new JsonArray
            {
                new JsonObject
                {
                    ["name"] = "overdue_triage",
                    ["description"] = "Inspect overdue tasks via read-only tools and propose a safe reprioritization ActionPlan.",
                },
                new JsonObject
                {
                    ["name"] = "split_complex_task",
                    ["description"] = "Find the highest-priority complex task lacking subtasks and propose actionable SplitSubtasks.",
                },
            },
        });

    private static string HandlePromptGet(JsonNode? idNode, JsonElement paramsEl)
    {
        if (!paramsEl.TryGetProperty("name", out var nameEl) || nameEl.ValueKind != JsonValueKind.String)
        {
            return BuildError(idNode, -32602, "Missing 'name' in prompts/get.");
        }

        var name = nameEl.GetString() ?? string.Empty;
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var userPrompt = name switch
        {
            "overdue_triage" => "Inspect overdue tasks using list_overdue_tasks and propose a safe ActionPlan to reprioritize and reschedule them.",
            "split_complex_task" => "Find the most complex active task without subtasks using search_tasks and propose actionable SplitSubtasks.",
            _ => null,
        };

        if (userPrompt is null)
        {
            return BuildError(idNode, -32602, $"Prompt not found: {name}");
        }

        return BuildResult(idNode, new JsonObject
        {
            ["description"] = $"TodoAgent prompt ({PromptRegistry.CurrentPromptVersion})",
            ["messages"] = new JsonArray
            {
                new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = new JsonObject
                    {
                        ["type"] = "text",
                        ["text"] = PromptRegistry.BuildTaskPlanningSystemPrompt(today) + "\n\nUser request: " + userPrompt,
                    },
                },
            },
        });
    }

    private async Task<string> HandleToolCallAsync(
        JsonNode? idNode,
        JsonElement paramsEl,
        CancellationToken cancellationToken)
    {
        if (!paramsEl.TryGetProperty("name", out var nameEl) || nameEl.ValueKind != JsonValueKind.String)
        {
            return BuildError(idNode, -32602, "Missing tool 'name' in tools/call.");
        }

        var toolName = nameEl.GetString() ?? string.Empty;
        var argsJson = paramsEl.TryGetProperty("arguments", out var argsEl) && argsEl.ValueKind == JsonValueKind.Object
            ? argsEl.GetRawText()
            : "{}";

        if (string.Equals(toolName, "validate_action_plan", StringComparison.Ordinal))
        {
            using var argsDoc = JsonDocument.Parse(argsJson);
            var planJson = argsDoc.RootElement.TryGetProperty("plan_json", out var pEl) && pEl.ValueKind == JsonValueKind.String
                ? pEl.GetString()
                : string.Empty;

            var validation = await _validator.ValidateAsync(planJson, cancellationToken).ConfigureAwait(false);
            var payload = JsonSerializer.Serialize(new
            {
                isValid = validation.IsValid,
                actionCount = validation.Plan?.Actions.Count ?? 0,
                summary = validation.Plan?.Summary,
                errors = validation.Errors,
            }, JsonOptions);

            return BuildToolContentResult(idNode, payload, isError: !validation.IsValid);
        }

        var result = await _readTools
            .ExecuteAsync(new LlmToolCall($"mcp_{Guid.NewGuid():N}", toolName, argsJson), cancellationToken)
            .ConfigureAwait(false);

        return BuildToolContentResult(idNode, result.JsonPayload, isError: !result.Succeeded);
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
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty("method", out var method)
        && method.ValueKind == JsonValueKind.String
        && method.GetString() is "initialize" or "notifications/initialized" or "notifications/cancelled";

    public void Dispose() => _stdoutGate.Dispose();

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

    private static string BuildToolContentResult(JsonNode? idNode, string text, bool isError) =>
        BuildResult(idNode, new JsonObject
        {
            ["content"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = text,
                },
            },
            ["isError"] = isError,
        });

    private static string BuildResult(JsonNode? idNode, JsonNode resultNode)
    {
        var resp = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = idNode?.DeepClone(),
            ["result"] = resultNode,
        };
        return resp.ToJsonString();
    }

    private static string BuildError(JsonNode? idNode, int code, string message)
    {
        var resp = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = idNode?.DeepClone(),
            ["error"] = new JsonObject
            {
                ["code"] = code,
                ["message"] = message,
            },
        };
        return resp.ToJsonString();
    }
}
