namespace TodoAgent.Agent.Llm;

public enum LlmRole
{
    System = 0,
    User = 1,
    Assistant = 2,
    Tool = 3,
}

public sealed record LlmToolCall(
    string Id,
    string Name,
    string ArgumentsJson);

public sealed record LlmMessage(
    LlmRole Role,
    string? Content,
    IReadOnlyList<LlmToolCall>? ToolCalls = null,
    string? ToolCallId = null,
    string? ToolName = null,
    string? ReasoningContent = null);

public sealed record LlmToolDefinition(
    string Name,
    string Description,
    string ParametersSchemaJson);

public sealed record LlmCompletionRequest(
    IReadOnlyList<LlmMessage> Messages,
    IReadOnlyList<LlmToolDefinition> Tools,
    double Temperature = 0.2,
    bool ResponseFormatJsonObject = false,
    IProgress<string>? OnStreamChunk = null,
    string? ResponseJsonSchema = null,
    string? ResponseSchemaName = null,
    int? MaxOutputTokens = null);

public sealed record LlmUsage(
    int PromptTokens,
    int CompletionTokens,
    bool IsEstimated);

public sealed record LlmCompletionResponse(
    string? Content,
    IReadOnlyList<LlmToolCall> ToolCalls,
    string ModelName,
    LlmUsage? Usage = null,
    string? FinishReason = null,
    string? ReasoningContent = null)
{
    public bool HasToolCalls => ToolCalls.Count > 0;
}

public sealed record LlmClientOptions(
    string BaseUrl,
    string Model,
    string ApiKey,
    int TimeoutSeconds = 45,
    int MaxTransientRetries = 2,
    int MaxOutputTokens = 8_192);
