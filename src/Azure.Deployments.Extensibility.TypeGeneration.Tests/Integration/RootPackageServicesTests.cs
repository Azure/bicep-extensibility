// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Immutable;
using System.Text.Json;
using Azure.Deployments.Extensibility.TypeGeneration.Backend.Packaging;
using Azure.Deployments.Extensibility.TypeGeneration.Diagnostics;
using Azure.Deployments.Extensibility.TypeGeneration.Tests.Support;
using Bicep.TypeGeneration.MSBuild.Aggregation;
using Bicep.TypeGeneration.MSBuild.Artifacts;
using Xunit;
using static Azure.Deployments.Extensibility.TypeGeneration.Tests.Support.ProductionPackageFixture;

namespace Azure.Deployments.Extensibility.TypeGeneration.Tests.Integration;

[Trait("Category", "Integration")]
public class RootPackageServicesTests(ProductionPackageFixture fixture) : IClassFixture<ProductionPackageFixture>
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RealProducerArtifacts_FeedComponentAggregationAndOwnedPublication(bool nonDefault)
    {
        var rootProject = await fixture.CreateAsync("net10.0");
        var storageProject = await fixture.CreateAsync("net10.0");
        var databaseProject = await fixture.CreateAsync("netstandard2.0");
        var sharedProject = await fixture.CreateAsync("netstandard2.0", authoring: false);
        File.WriteAllText(Model(rootProject), """
            using Azure.Deployments.Extensibility.TypeGeneration.Attributes;
            [ResourceType("Repository", "v3")]
            public class Repository { public string Visibility { get; set; } = ""; }
            [BicepConfiguration]
            public class Settings { public string? Organization { get; set; } }
            """);
        File.WriteAllText(Model(storageProject), """
            using Azure.Deployments.Extensibility.TypeGeneration.Attributes;
            [ResourceType("Repository", ApiVersions = new[] { "v1", "v2" })]
            public class Repository { public string? Description { get; set; } }
            [BicepConfiguration]
            public class Settings { public double Bad { get; set; } }
            """);
        File.WriteAllText(Model(databaseProject), """
            using Azure.Deployments.Extensibility.TypeGeneration.Attributes;
            [ResourceType("Database", "v1")]
            public class Database { public string Name { get; set; } = ""; }
            """);
        var root = Descriptor(await fixture.BuildAsync(rootProject));
        var storage = Descriptor(await fixture.BuildAsync(storageProject));
        var database = Descriptor(await fixture.BuildAsync(databaseProject));
        var shared = Descriptor(await fixture.BuildAsync(sharedProject));
        var output = RootArtifactFixture.Output(root, nonDefault ? Path.Combine(fixture.Root, Guid.NewGuid().ToString("N") + ".tgz") : null);
        var request = new RootPackageGenerationRequest(root.BuildInstance, new(root, [storage, shared, database, root, shared]),
            fixture.Version, true, new("Example", "1.2"), output, true);
        var service = new RootPackageGenerationService();
        var result = await service.GenerateAsync(request);
        Assert.True(result.Succeeded, string.Join("\n", result.Diagnostics.Select(value => value.Diagnostic.Message)));
        Assert.Equal(TypeGenDiagnosticCodes.IgnoredDependencyConfiguration, Assert.Single(result.Diagnostics).Diagnostic.Code);
        var packageBytes = File.ReadAllBytes(result.PackagePath!);
        var packageTime = File.GetLastWriteTimeUtc(result.PackagePath!);
        var files = TypeGenerationArchiveReader.Read(packageBytes.ToImmutableArray());
        using var index = JsonDocument.Parse(files.IndexJson.AsMemory());
        Assert.Equal(["Database@v1", "Repository@v1", "Repository@v2", "Repository@v3"],
            index.RootElement.GetProperty("resources").EnumerateObject().Select(value => value.Name));
        Assert.Equal("1.2", index.RootElement.GetProperty("settings").GetProperty("version").GetString());
        Assert.True(index.RootElement.GetProperty("settings").TryGetProperty("configurationType", out _));
        Assert.False(index.RootElement.TryGetProperty("resourceFunctions", out _));
        Assert.False(index.RootElement.TryGetProperty("namespaceFunctions", out _));
        using var types = JsonDocument.Parse(files.TypesJson.AsMemory());
        JsonElement Body(string key)
        {
            var reference = index.RootElement.GetProperty("resources").GetProperty(key).GetProperty("$ref").GetString()!;
            var resource = types.RootElement[int.Parse(reference[(reference.LastIndexOf('/') + 1)..], System.Globalization.CultureInfo.InvariantCulture)];
            Assert.Equal(31, resource.GetProperty("readableScopes").GetInt32());
            Assert.Equal(31, resource.GetProperty("writableScopes").GetInt32());
            var body = resource.GetProperty("body").GetProperty("$ref").GetString()!;
            return types.RootElement[int.Parse(body[2..], System.Globalization.CultureInfo.InvariantCulture)];
        }
        Assert.True(Body("Repository@v1").GetProperty("properties").TryGetProperty("description", out _));
        Assert.True(Body("Repository@v3").GetProperty("properties").TryGetProperty("visibility", out _));
        Assert.False(Body("Repository@v3").GetProperty("properties").TryGetProperty("description", out _));

        File.AppendAllText(Model(storageProject), "\n// provenance changes, schema does not\n");
        var newStorage = Descriptor(await fixture.BuildAsync(storageProject));
        Assert.NotEqual(storage.ManifestContentHash, newStorage.ManifestContentHash);
        var stale = await service.GenerateAsync(request);
        Assert.False(stale.Succeeded);
        Assert.Equal(packageBytes, File.ReadAllBytes(result.PackagePath!));
        var current = request with { Artifacts = new(root, [database, root, newStorage, shared]) };
        var reused = await service.GenerateAsync(current);
        Assert.True(reused.Succeeded);
        Assert.False(reused.Changed);
        Assert.Equal(packageTime, File.GetLastWriteTimeUtc(reused.PackagePath!));

        File.WriteAllText(Model(rootProject), File.ReadAllText(Model(rootProject)).Replace("\"v3\"", "\"v2\"", StringComparison.Ordinal));
        var conflictingRoot = Descriptor(await fixture.BuildAsync(rootProject));
        var beforeCarrier = File.ReadAllBytes(conflictingRoot.CarrierPath);
        var conflict = await service.GenerateAsync(current with
        {
            CurrentRoot = conflictingRoot.BuildInstance,
            Artifacts = new(conflictingRoot, [conflictingRoot, newStorage, database, shared]),
        });
        Assert.False(conflict.Succeeded);
        var duplicate = Assert.Single(conflict.Diagnostics, value => value.Diagnostic.Code == TypeGenDiagnosticCodes.DuplicateResourceName);
        Assert.Equal(2, RootDiagnosticReporter.Render(duplicate).Length);
        Assert.Equal(beforeCarrier, File.ReadAllBytes(conflictingRoot.CarrierPath));
        Assert.False(File.Exists(conflictingRoot.PendingMarkerPath));
        Assert.Equal(packageBytes, File.ReadAllBytes(result.PackagePath!));
        Assert.Equal(packageTime, File.GetLastWriteTimeUtc(result.PackagePath!));
    }

    private static string Model(string project) => Path.Combine(Path.GetDirectoryName(project)!, "Model.cs");

    private static ManifestArtifactDescriptor Descriptor(PackageBuildResult result)
    {
        result.Passed();
        var line = Assert.Single(result.Log.Split('\n').Select(value => value.Trim()), value => value.StartsWith("TGTEST_DESCRIPTOR|", StringComparison.Ordinal));
        var fields = line.Split('|');
        Assert.Equal(18, fields.Length);
        Assert.Equal(fields[2], fields[3]);
        return new ManifestArtifactDescriptor(new(fields[6], fields[1], fields[9], fields[10], fields[11].Length == 0 ? null : fields[11], fields[8]),
            int.Parse(fields[12], System.Globalization.CultureInfo.InvariantCulture), fields[7], fields[13], fields[14],
            fields[3], fields[15], fields[16], fields[17], fields[4], Guid.ParseExact(fields[5], "D")).Normalize(fields[7]);
    }
}
