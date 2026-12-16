using System.Reflection;

namespace TodoAgent.Domain;

/// <summary>
/// Assembly marker for the pure domain layer.
/// </summary>
public static class DomainAssembly
{
    public static Assembly Reference => typeof(DomainAssembly).Assembly;
}
