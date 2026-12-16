using TodoAgent.Agent.Orchestration;

namespace TodoAgent.Desktop.ViewModels;

public sealed class TraceStepViewModel
{
    public TraceStepViewModel(AgentTraceStep step)
    {
        ArgumentNullException.ThrowIfNull(step);
        StepNumber = step.StepNumber;
        KindBadge = step.Kind switch
        {
            AgentTraceStepKind.LlmCall => "LLM",
            AgentTraceStepKind.ToolCall => "TOOL",
            AgentTraceStepKind.Validation => "GATE",
            AgentTraceStepKind.Retry => "RETRY",
            AgentTraceStepKind.Error => "ERR",
            _ => "STEP",
        };
        Name = step.Name;
        DurationDisplay = $"{step.DurationMs} ms";
        InputSummary = step.InputSummary;
        OutputSummary = step.OutputSummary;
        Succeeded = step.Succeeded;
        StatusMark = step.Succeeded ? "✓" : "✗";
    }

    public int StepNumber { get; }

    public string KindBadge { get; }

    public string Name { get; }

    public string DurationDisplay { get; }

    public string InputSummary { get; }

    public string OutputSummary { get; }

    public bool Succeeded { get; }

    public string StatusMark { get; }
}
