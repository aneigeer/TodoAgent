using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace TodoAgent.Agent.Observability;

/// <summary>
/// OpenTelemetry-compatible diagnostics primitives (ActivitySource + Meter) for tracing
/// agent runs, LLM calls, tool executions, retries, and token consumption.
/// </summary>
public static class AgentTelemetry
{
    public const string SourceName = "TodoAgent.Agent";
    public const string Version = "2.0.0";

    public static readonly ActivitySource ActivitySource = new(SourceName, Version);
    public static readonly Meter Meter = new(SourceName, Version);

    public static readonly Counter<long> LlmRequestsTotal =
        Meter.CreateCounter<long>("todoagent.llm.requests", unit: "{request}", description: "Total LLM completion requests.");

    public static readonly Counter<long> LlmTokensTotal =
        Meter.CreateCounter<long>("todoagent.llm.tokens", unit: "{token}", description: "Total prompt and completion tokens.");

    public static readonly Counter<long> LlmRetriesTotal =
        Meter.CreateCounter<long>("todoagent.llm.retries", unit: "{retry}", description: "Total validation/repair retries.");

    public static readonly Counter<long> ToolCallsTotal =
        Meter.CreateCounter<long>("todoagent.tool.calls", unit: "{call}", description: "Total read-only tool calls executed.");

    public static readonly Histogram<double> AgentRunDurationMs =
        Meter.CreateHistogram<double>("todoagent.agent.run.duration", unit: "ms", description: "End-to-end agent run duration in milliseconds.");
}
