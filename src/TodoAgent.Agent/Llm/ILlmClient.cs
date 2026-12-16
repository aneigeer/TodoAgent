namespace TodoAgent.Agent.Llm;

public interface ILlmClient
{
    string ModeName { get; }

    string ModelName { get; }

    Task<LlmCompletionResponse> CompleteAsync(
        LlmCompletionRequest request,
        CancellationToken cancellationToken = default);
}
