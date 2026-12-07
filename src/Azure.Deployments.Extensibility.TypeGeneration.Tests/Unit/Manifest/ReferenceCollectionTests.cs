// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Reflection;
using Azure.Deployments.Extensibility.TypeGeneration.Tests.Support;
using Xunit;

namespace Azure.Deployments.Extensibility.TypeGeneration.Tests.Unit.Manifest;

[Trait("Category", "Unit")]
public class ReferenceCollectionTests
{
    [Theory]
    [InlineData("capture")]
    [InlineData("missing")]
    [InlineData("booleans")]
    [InlineData("modes")]
    [InlineData("visual-studio")]
    [InlineData("responses")]
    [InlineData("combine")]
    [InlineData("cancellation")]
    public async Task ReferenceContracts_AreCheckedInAnIsolatedBuildHost(string scenario)
    {
        using var directory = new RootArtifactFixture();
        var configuration = typeof(ReferenceCollectionTests).Assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()!.Configuration;
        var helper = Path.Combine(RealProjectFixture.RepositoryRoot, "src", "Azure.Deployments.Extensibility.TypeGeneration.Tests",
            "Fixtures", "BuildPackage", "BuildLogInspector", "bin", configuration, "net10.0", "BuildLogInspector.dll");
        var result = await RealProjectFixture.RunProcessAsync(directory.DirectoryPath, [helper, "collection-check", scenario, directory.DirectoryPath]);
        Assert.True(result.ExitCode == 0, result.Output + result.Error);
    }
}
