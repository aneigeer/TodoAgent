using System.Reflection;

namespace TodoAgent.Infrastructure;

/// <summary>
/// Assembly marker for the infrastructure layer.
/// </summary>
public static class InfrastructureAssembly
{
    public static Assembly Reference => typeof(InfrastructureAssembly).Assembly;
}
