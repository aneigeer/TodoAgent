using System.Reflection;

namespace TodoAgent.Agent;

/// <summary>
/// Assembly marker for the AI planning agent layer.
/// </summary>
public static class AgentAssembly
{
    public static Assembly Reference => typeof(AgentAssembly).Assembly;
}
