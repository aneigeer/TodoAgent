namespace TodoAgent.Agent.Llm;

/// <summary>
/// Language- and structure-aware token estimator replacing naive <c>chars / 3.5</c>.
/// Differentiates CJK ideographs/kana (~1.4 tokens/char), JSON/code punctuation (~0.5 tokens/char),
/// and ASCII prose (~0.28 tokens/char), plus per-message chat-template framing overhead.
/// </summary>
public static class TokenEstimator
{
    private const double MessageFramingOverhead = 4.0;

    public static int EstimateText(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        double tokens = 0;
        foreach (var ch in text)
        {
            if (IsCjk(ch))
            {
                tokens += 1.4;
            }
            else if (ch is '{' or '}' or '[' or ']' or '"' or ':' or ',' or '\\' or '\n')
            {
                tokens += 0.5;
            }
            else if (ch <= 0x7F)
            {
                tokens += 0.28;
            }
            else
            {
                tokens += 1.0;
            }
        }

        return Math.Max(1, (int)Math.Ceiling(tokens));
    }

    public static int EstimateMessage(LlmMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        double total = MessageFramingOverhead
            + EstimateText(message.Content)
            + EstimateText(message.ToolCallId)
            + EstimateText(message.ToolName)
            + EstimateText(message.ReasoningContent);

        if (message.ToolCalls is { Count: > 0 })
        {
            foreach (var tc in message.ToolCalls)
            {
                total += 8 + EstimateText(tc.Id) + EstimateText(tc.Name) + EstimateText(tc.ArgumentsJson);
            }
        }

        return (int)Math.Ceiling(total);
    }

    public static int EstimateMessages(IReadOnlyList<LlmMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var total = 3; // Assistant reply priming tokens
        for (var i = 0; i < messages.Count; i++)
        {
            total += EstimateMessage(messages[i]);
        }

        return total;
    }

    private static bool IsCjk(char ch) =>
        (ch >= '\u4E00' && ch <= '\u9FFF')
        || (ch >= '\u3400' && ch <= '\u4DBF')
        || (ch >= '\u3000' && ch <= '\u30FF')
        || (ch >= '\uFF00' && ch <= '\uFFEF')
        || (ch >= '\uAC00' && ch <= '\uD7AF');
}
