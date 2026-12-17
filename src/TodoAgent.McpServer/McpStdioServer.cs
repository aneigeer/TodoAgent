using System.Text.Json;
using System.Text.Json.Nodes;
using TodoAgent.Agent.Llm;
using TodoAgent.Agent.Tools;
using TodoAgent.Agent.Validation;

namespace TodoAgent.McpServer;

/// <summary>
/// Headless Model Context Protocol (MCP) JSON-RPC 2.0 server over stdio.
/// Exposes TodoAgent's compile-time read-only tools (including Hybrid RRF Search) and
/// deterministic <see cref="ActionPlanValidator"/> guardrail to external IDE / AI Agent clients.
/// Validates JSON-RPC 2.0 framing, applies per-request timeouts, and catches runtime faults
/// into structured -32603 responses without crashing the stdio host.
/// </summary>
public sealed class McpStdioServer
{
    public const string ProtocolVersion = "2024-11-05";
    private static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(30);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly TodoReadTools _readTools;
    private readonly ActionPlanValidator _validator;
    private readonly TextWriter _errorLog;
    private readonly TimeSpan _requestTimeout;

    public McpStdioServer(
        TodoReadTools readTools,
        ActionPlanValidator validator,
        TextWriter? errorLog = null,
        TimeSpan? requestTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(readTools);
        ArgumentNullException.ThrowIfNull(validator);
        _readTools = readTools;
        _validator = validator;
        _errorLog = errorLog ?? TextWriter.Null;
        _requestTimeout = requestTimeout is { } t && t > TimeSpan.Zero ? t : DefaultRequestTimeout;
    }

    public async Task RunAsync(TextReader input, TextWriter output, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);

        while (!cancellationToken.IsCancellationRequested)
        {
            string? line;
            try
            {
                line = await input.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            if (line is null)
            {
                break;
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            var response = await HandleLineAsync(line, cancellationToken).ConfigureAwait(false);
            if (response is not null)
            {
                await output.WriteLineAsync(response.AsMemory(), cancellationToken).ConfigureAwait(false);
                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public async Task<string?> HandleLineAsync(string rawJsonLine, CancellationToken cancellationToken = default)
    {
        JsonNode? idNode = null;
        try
        {
            using var doc = JsonDocument.Parse(rawJsonLine);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return BuildError(null, -32600, "Invalid Request: root must be a JSON object.");
            }

            if (root.TryGetProperty("id", out var idEl) && idEl.ValueKind != JsonValueKind.Null)
            {
                idNode = JsonNode.Parse(idEl.GetRawText());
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

            using var requestCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            requestCts.CancelAfter(_requestTimeout);

            return method switch
            {
                "initialize" => BuildResult(idNode, new JsonObject
                {
                    ["protocolVersion"] = ProtocolVersion,
                    ["capabilities"] = new JsonObject
                    {
                        ["tools"] = new JsonObject { ["listChanged"] = false },
                    },
                    ["serverInfo"] = new JsonObject
                    {
                        ["name"] = "todoagent-mcp",
                        ["version"] = "2.1.0",
                    },
                }),
                "notifications/initialized" => null,
                "ping" => BuildResult(idNode, new JsonObject
                {
                    ["status"] = "ok",
                    ["protocolVersion"] = ProtocolVersion,
                }),
                "tools/list" => BuildToolsList(idNode),
                "tools/call" => hasParams
                    ? await HandleToolCallAsync(idNode, paramsEl, requestCts.Token).ConfigureAwait(false)
                    : BuildError(idNode, -32602, "Invalid params for tools/call."),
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
            LogError("MCP request timed out after " + _requestTimeout.TotalSeconds + "s.");
            return BuildError(idNode, -32603, $"Internal error: request timed out after {_requestTimeout.TotalSeconds:F0}s.");
        }
        catch (Exception ex)
        {
            LogError($"Unhandled MCP exception ({ex.GetType().Name}): {ex.Message}");
            return BuildError(idNode, -32603, $"Internal error: {ex.Message}");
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
