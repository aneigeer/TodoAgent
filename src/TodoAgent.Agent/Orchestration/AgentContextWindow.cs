using System.Text.Json;
using TodoAgent.Agent.Llm;

namespace TodoAgent.Agent.Orchestration;

internal static class AgentContextWindow
{
    internal static int TrimContextWindowIfNeeded(List<LlmMessage> messages, int maxContextChars)
    {
        var totalChars = messages.Sum(MeasureMessageChars);
        if (totalChars <= maxContextChars)
        {
            return 0;
        }

        var modifiedOrRemoved = 0;

        // 1. Evict oldest protocol-atomic groups from messages[2..] without splitting Assistant(tool_calls) from Tool responses.
        if (messages.Count > 3)
        {
            var groups = BuildAtomicGroups(messages, startIndex: 2);
            var removedMessages = 0;
            var groupIndex = 0;
            while (totalChars > maxContextChars && groupIndex < groups.Count - 1)
            {
                var group = groups[groupIndex++];
                totalChars -= group.CharCount;
                removedMessages += group.Length;
            }

            if (removedMessages > 0)
            {
                messages.RemoveRange(2, removedMessages);
                modifiedOrRemoved += removedMessages;
            }
        }

        // 2. Single-payload guard: if a remaining oversized Tool response or User transcript still exceeds maxContextChars,
        // truncate its body cleanly instead of sending an over-limit payload that triggers HTTP 400.
        if (totalChars > maxContextChars)
        {
            const string suffix = "\n...[truncated to fit context window]";
            for (var i = messages.Count - 1; i >= 1 && totalChars > maxContextChars; i--)
            {
                var msg = messages[i];
                if (msg.Role is not (LlmRole.Tool or LlmRole.User) || string.IsNullOrEmpty(msg.Content))
                {
                    continue;
                }

                var excess = totalChars - maxContextChars;
                var minKeep = msg.Role == LlmRole.Tool ? 0 : Math.Min(512, msg.Content.Length);
                var targetLen = Math.Max(minKeep, msg.Content.Length - excess - suffix.Length);
                if (targetLen < msg.Content.Length)
                {
                    var oldLen = msg.Content.Length;
                    if (targetLen > 0 && char.IsHighSurrogate(msg.Content[targetLen - 1]))
                    {
                        targetLen--;
                    }

                    var truncated = msg.Role == LlmRole.Tool
                        ? TruncateToolOutput(msg.Content, oldLen - excess)
                        : msg.Content[..targetLen] + suffix;
                    if (truncated.Length >= oldLen)
                    {
                        continue;
                    }
                    messages[i] = msg with { Content = truncated };
                    totalChars -= oldLen - truncated.Length;
                    modifiedOrRemoved++;
                }
            }
        }

        return modifiedOrRemoved;
    }

    private static string TruncateToolOutput(string content, int available)
    {
        // JSON escaping can expand the preview. Fit the serialized payload to the actual budget.
        var result = """{"truncated":true}""";
        var low = 0;
        var high = Math.Min(content.Length, available);
        while (low <= high)
        {
            var mid = low + (high - low) / 2;
            var length = mid > 0 && char.IsHighSurrogate(content[mid - 1]) ? mid - 1 : mid;
            var preview = content[..length] + " [truncated to fit context window]";
            var candidate = JsonSerializer.Serialize(new { truncated = true, preview }, TruncatedToolJsonOptions);
            if (candidate.Length <= available)
            {
                result = candidate;
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }

        return result;
    }

    private static readonly JsonSerializerOptions TruncatedToolJsonOptions = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    internal static int EstimatePrompt(IReadOnlyList<LlmMessage> messages, IReadOnlyList<LlmToolDefinition> tools) =>
        TokenEstimator.EstimateMessages(messages) + (tools.Count == 0
            ? TokenEstimator.EstimateText(PromptRegistry.ActionPlanJsonSchema)
            : tools.Sum(tool => TokenEstimator.EstimateText(tool.Name)
                + TokenEstimator.EstimateText(tool.Description) + TokenEstimator.EstimateText(tool.ParametersSchemaJson)));

    internal static int MeasureMessageChars(LlmMessage message)
    {
        var len = (message.Content?.Length ?? 0)
            + (message.ToolCallId?.Length ?? 0)
            + (message.ToolName?.Length ?? 0)
            + (message.ReasoningContent?.Length ?? 0);

        if (message.ToolCalls is { Count: > 0 })
        {
            foreach (var tc in message.ToolCalls)
            {
                len += (tc.Id?.Length ?? 0) + (tc.Name?.Length ?? 0) + (tc.ArgumentsJson?.Length ?? 0) + 16;
            }
        }

        return len;
    }

    private static List<(int Length, int CharCount)> BuildAtomicGroups(
        List<LlmMessage> messages,
        int startIndex)
    {
        var groups = new List<(int Length, int CharCount)>();
        var i = startIndex;
        while (i < messages.Count)
        {
            var current = messages[i];
            if (current.Role == LlmRole.Assistant && current.ToolCalls is { Count: > 0 })
            {
                var groupStart = i;
                var chars = MeasureMessageChars(current);
                i++;
                while (i < messages.Count && messages[i].Role == LlmRole.Tool)
                {
                    chars += MeasureMessageChars(messages[i]);
                    i++;
                }

                groups.Add((i - groupStart, chars));
            }
            else if (current.Role == LlmRole.Assistant
                     && i + 1 < messages.Count
                     && messages[i + 1].Role == LlmRole.User)
            {
                var chars = MeasureMessageChars(current) + MeasureMessageChars(messages[i + 1]);
                groups.Add((2, chars));
                i += 2;
            }
            else
            {
                groups.Add((1, MeasureMessageChars(current)));
                i++;
            }
        }

        return groups;
    }
}
