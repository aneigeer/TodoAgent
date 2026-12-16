using TodoAgent.Agent;

namespace TodoAgent.Tests.Agent;

public sealed class AgentArchitectureTests
{
    [Fact]
    public void AgentAssembly_ShouldNotReferenceInfrastructureOrDesktop()
    {
        var referencedNames = AgentAssembly.Reference
            .GetReferencedAssemblies()
            .Select(a => a.Name)
            .ToHashSet(StringComparer.Ordinal);

        Assert.DoesNotContain("TodoAgent.Infrastructure", referencedNames);
        Assert.DoesNotContain("TodoAgent.Desktop", referencedNames);
    }
}
