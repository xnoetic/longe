using Longe.Agent.Core;
using Longe.Agent.Core.Ports;

namespace Longe.Agent.Core.Tests;

// #185, D-88. Verifies Longe.Agent.Core and Longe.Agent.Core.Tests have zero compile/runtime
// references to Longe.LocalStorage or desktop Longe.Agent, and enforces blind secret vault API shape (R-8).
public sealed class AssemblyBoundaryTests
{
    [Fact]
    public void CoreAssemblyHasZeroReferenceToLocalStorageOrDesktopAgent()
    {
        var referenced = typeof(CoreAgentEngine).Assembly
            .GetReferencedAssemblies()
            .Select(a => a.Name)
            .ToArray();

        Assert.DoesNotContain(referenced, name =>
            string.Equals(name, "Longe.LocalStorage", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(referenced, name =>
            string.Equals(name, "Longe.Agent", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void CoreTestAssemblyHasZeroReferenceToLocalStorageOrDesktopAgent()
    {
        var referenced = typeof(AssemblyBoundaryTests).Assembly
            .GetReferencedAssemblies()
            .Select(a => a.Name)
            .ToArray();

        Assert.DoesNotContain(referenced, name =>
            string.Equals(name, "Longe.LocalStorage", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(referenced, name =>
            string.Equals(name, "Longe.Agent", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(referenced, name =>
            string.Equals(name, "Longe.Agent.Core", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void SecretVaultPortIsStrictlyWriteOnlyBlindUsage_R8()
    {
        var methods = typeof(ISecretVaultPort).GetMethods();
        Assert.DoesNotContain(methods, m =>
            m.Name.StartsWith("Get", StringComparison.OrdinalIgnoreCase) ||
            m.Name.StartsWith("Read", StringComparison.OrdinalIgnoreCase) ||
            m.Name.StartsWith("Resolve", StringComparison.OrdinalIgnoreCase));

        Assert.Contains(methods, m => m.Name == nameof(ISecretVaultPort.SetSecretAsync));
        Assert.Contains(methods, m => m.Name == nameof(ISecretVaultPort.DeleteSecretAsync));
        Assert.Contains(methods, m => m.Name == nameof(ISecretVaultPort.DeleteScopeAsync));
        Assert.Contains(methods, m => m.Name == nameof(ISecretVaultPort.HasSecretAsync));
        Assert.Contains(methods, m => m.Name == nameof(ISecretVaultPort.UseSecretAsync));
    }
}
