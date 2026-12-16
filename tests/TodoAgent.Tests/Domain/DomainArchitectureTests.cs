using TodoAgent.Domain;

namespace TodoAgent.Tests.Domain;

public sealed class DomainArchitectureTests
{
    [Fact]
    public void DomainAssembly_ShouldHaveZeroThirdPartyOrUpperLayerDependencies()
    {
        var referencedNames = DomainAssembly.Reference
            .GetReferencedAssemblies()
            .Select(a => a.Name)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .ToList();

        Assert.All(referencedNames, name =>
            Assert.True(
                name!.StartsWith("System.", StringComparison.Ordinal)
                || string.Equals(name, "System", StringComparison.Ordinal)
                || string.Equals(name, "netstandard", StringComparison.Ordinal),
                $"Domain layer must stay pure C#, but referenced '{name}'."));
    }
}
