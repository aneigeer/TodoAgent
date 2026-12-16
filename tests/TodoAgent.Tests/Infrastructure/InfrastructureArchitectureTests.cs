using TodoAgent.Infrastructure;

namespace TodoAgent.Tests.Infrastructure;

public sealed class InfrastructureArchitectureTests
{
    [Fact]
    public void InfrastructureAssembly_ShouldNotReferenceAgentOrDesktop()
    {
        var referencedNames = InfrastructureAssembly.Reference
            .GetReferencedAssemblies()
            .Select(a => a.Name)
            .ToHashSet(StringComparer.Ordinal);

        Assert.DoesNotContain("TodoAgent.Agent", referencedNames);
        Assert.DoesNotContain("TodoAgent.Desktop", referencedNames);
    }
}
