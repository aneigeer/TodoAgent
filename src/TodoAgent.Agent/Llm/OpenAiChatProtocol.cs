using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TodoAgent.Agent.Llm;

internal enum ChatResponseFormatMode
{
    None = 0,
    JsonObject = 1,
    JsonSchema = 2,
}

/// <summary>
/// Serializes OpenAI-compatible Chat Completions requests and parses JSON / SSE streaming responses.
/// </summary>
internal static class OpenAiChatProtocol
{
    public static JsonObject BuildPayload(
        LlmClientOptions options,
        LlmCompletionRequest request,
        ChatResponseFormatMode formatMode,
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

        var usesReasoningTokens = options.Model.StartsWith("o1", StringComparison.OrdinalIgnoreCase)
            || options.Model.StartsWith("o3", StringComparison.OrdinalIgnoreCase)
            || options.Model.StartsWith("o4", StringComparison.OrdinalIgnoreCase)
            || options.Model.StartsWith("gpt-5", StringComparison.OrdinalIgnoreCase);
        var outputLimit = Math.Max(1, Math.Min(options.MaxOutputTokens, request.MaxOutputTokens ?? int.MaxValue));

        var root = new JsonObject
        {
            ["model"] = options.Model,
            ["messages"] = messagesArray,
            [usesReasoningTokens ? "max_completion_tokens" : "max_tokens"] = outputLimit,
        };
        if (!usesReasoningTokens)
        {
            root["temperature"] = request.Temperature;
        }

        if (request.Tools.Count > 0)
        {
            var toolsArray = new JsonArray();
            foreach (var tool in request.Tools)
            {
                toolsArray.Add(new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = tool.Name,
                        ["description"] = tool.Description,
                        ["parameters"] = JsonNode.Parse(tool.ParametersSchemaJson) ?? new JsonObject(),
                    },
                });
            }

            root["tools"] = toolsArray;
            root["tool_choice"] = "auto";
        }
        else if (formatMode == ChatResponseFormatMode.JsonSchema && !string.IsNullOrWhiteSpace(request.ResponseJsonSchema))
        {
            root["response_format"] = new JsonObject
            {
                ["type"] = "json_schema",
                ["json_schema"] = new JsonObject
                {
                    ["name"] = string.IsNullOrWhiteSpace(request.ResponseSchemaName) ? "structured_output" : request.ResponseSchemaName,
                    ["strict"] = true,
                    ["schema"] = JsonNode.Parse(request.ResponseJsonSchema) ?? new JsonObject(),
                },
            };
        }
        else if (formatMode == ChatResponseFormatMode.JsonObject)
        {
            root["response_format"] = new JsonObject { ["type"] = "json_object" };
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

    public static async Task<LlmCompletionResponse> ParseSseStreamAsync(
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

            while (await reader.ReadLineAsync(timeoutToken).ConfigureAwait(false) is { } line)
            {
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

                model = ReadString(root, "model") ?? model;
                usage = ReadUsage(root) ?? usage;

                if (!root.TryGetProperty("choices", out var choices)
                    || choices.ValueKind != JsonValueKind.Array
                    || choices.GetArrayLength() == 0)
                {
                    continue;
                }

                var first = choices[0];
                finishReason = ReadString(first, "finish_reason") ?? finishReason;

                if (!first.TryGetProperty("delta", out var deltaEl) || deltaEl.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (ReadString(deltaEl, "content") is { Length: > 0 } chunk)
                {
                    contentBuilder.Append(chunk);
                    markChunkEmitted();
                    onStreamChunk.Report(chunk);
                }

                if (ReadString(deltaEl, "reasoning_content") is { Length: > 0 } rChunk)
                {
                    reasoningBuilder.Append(rChunk);
                }

                if (deltaEl.TryGetProperty("tool_calls", out var tcArray) && tcArray.ValueKind == JsonValueKind.Array)
                {
                    AccumulateToolCallDeltas(tcArray, toolAccumulators);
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

    public static LlmCompletionResponse ParseResponse(string body, string fallbackModel)
    {
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("LLM response root must be a JSON object.");
        }

        var model = ReadString(root, "model") ?? fallbackModel;
        var usage = ReadUsage(root);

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

        var finishReason = ReadString(firstChoice, "finish_reason");
        ValidateFinishReason(finishReason);

        if (!firstChoice.TryGetProperty("message", out var messageEl) || messageEl.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("LLM response choice[0] is missing a valid 'message' object.");
        }

        var content = ReadString(messageEl, "content");
        var reasoningContent = ReadString(messageEl, "reasoning_content");
        var toolCalls = ParseToolCalls(messageEl);

        return new LlmCompletionResponse(content, toolCalls, model, usage, finishReason, reasoningContent);
    }

    private static List<LlmToolCall> ParseToolCalls(JsonElement messageEl)
    {
        var toolCalls = new List<LlmToolCall>();
        if (!messageEl.TryGetProperty("tool_calls", out var toolCallsEl) || toolCallsEl.ValueKind != JsonValueKind.Array)
        {
            return toolCalls;
        }

        foreach (var tc in toolCallsEl.EnumerateArray())
        {
            if (tc.ValueKind != JsonValueKind.Object)
            {
                throw new JsonException("LLM tool_call entry must be a JSON object.");
            }

            if (!tc.TryGetProperty("function", out var fn) || fn.ValueKind != JsonValueKind.Object)
            {
                throw new JsonException("LLM tool_call entry is missing a valid 'function' object.");
            }

            var name = ReadString(fn, "name")
                ?? throw new JsonException("LLM tool_call function is missing a valid 'name' string.");
            var id = ReadString(tc, "id") ?? Guid.NewGuid().ToString("N");
            var args = ReadString(fn, "arguments") ?? "{}";
            toolCalls.Add(new LlmToolCall(id, name, args));
        }

        return toolCalls;
    }

    private static void AccumulateToolCallDeltas(
        JsonElement tcArray, SortedDictionary<int, StreamToolCallAccumulator> accumulators)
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

            if (!accumulators.TryGetValue(index, out var acc))
            {
                acc = new StreamToolCallAccumulator();
                accumulators[index] = acc;
            }

            if (ReadString(tcDelta, "id") is { Length: > 0 } idPart)
            {
                acc.Id = idPart;
            }

            if (tcDelta.TryGetProperty("function", out var fnEl) && fnEl.ValueKind == JsonValueKind.Object)
            {
                if (ReadString(fnEl, "name") is { } namePart)
                {
                    acc.Name.Append(namePart);
                }

                if (ReadString(fnEl, "arguments") is { } argsPart)
                {
                    acc.Arguments.Append(argsPart);
                }
            }
        }
    }

    private static LlmUsage? ReadUsage(JsonElement root)
    {
        if (!root.TryGetProperty("usage", out var usageEl) || usageEl.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var pt = usageEl.TryGetProperty("prompt_tokens", out var ptEl) && ptEl.TryGetInt32(out var p) ? p : 0;
        var ct = usageEl.TryGetProperty("completion_tokens", out var ctEl) && ctEl.TryGetInt32(out var c) ? c : 0;
        return new LlmUsage(pt, ct, IsEstimated: false);
    }

    private static string? ReadString(JsonElement el, string propertyName) =>
        el.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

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
