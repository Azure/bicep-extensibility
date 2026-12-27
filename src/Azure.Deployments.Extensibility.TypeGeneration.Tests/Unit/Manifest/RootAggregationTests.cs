// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Immutable;
using System.Text.Json;
using Azure.Deployments.Extensibility.TypeGeneration;
using Azure.Deployments.Extensibility.TypeGeneration.Backend;
using Azure.Deployments.Extensibility.TypeGeneration.Diagnostics;
using Azure.Deployments.Extensibility.TypeGeneration.Roslyn;
using Azure.Deployments.Extensibility.TypeGeneration.Semantics;
using Azure.Deployments.Extensibility.TypeGeneration.Tests.Support;
using Bicep.TypeGeneration.MSBuild.Aggregation;
using Xunit;
using static Azure.Deployments.Extensibility.TypeGeneration.Tests.Support.RootArtifactFixture;

namespace Azure.Deployments.Extensibility.TypeGeneration.Tests.Unit.Manifest;

[Trait("Category", "Unit")]
public class RootAggregationTests
{
    [Fact]
    public void DisjointDefinitions_KeepOriginalBodiesAndVersionOrder()
    {
        var old = Resource("Repository", ["v2", "v1"], Object("Old", Property("legacy")));
        var current = Resource("Repository", ["v3"], Object("Current", Property("current")));
        var root = Origin("Root");
        var child = Origin("Child");
        var result = Aggregate(root, new(root, Contribution(current)), new(child, Contribution(old)));
        Assert.NotNull(result.Model);
        Assert.Same(old, result.Model.ResourceTypes[0]);
        Assert.Same(current, result.Model.ResourceTypes[1]);
        Assert.Equal(["v2", "v1"], old.ApiVersions.ToArray());
        var package = new TypeGenerationPackageGenerator().Generate(result.Model).Package!;
        using var index = JsonDocument.Parse(package.IndexJson.AsMemory());
        Assert.Equal(["Repository@v1", "Repository@v2", "Repository@v3"], index.RootElement.GetProperty("resources").EnumerateObject().Select(value => value.Name));
        using var types = JsonDocument.Parse(package.TypesJson.AsMemory());
        var resources = types.RootElement.EnumerateArray().Where(value => value.GetProperty("$type").GetString() == "ResourceType").ToArray();
        var v1 = resources.Single(value => value.GetProperty("name").GetString() == "Repository@v1");
        var v3 = resources.Single(value => value.GetProperty("name").GetString() == "Repository@v3");
        Assert.NotEqual(v1.GetProperty("body").GetProperty("$ref").GetString(), v3.GetProperty("body").GetProperty("$ref").GetString());
    }

    [Theory]
    [InlineData("overlap")]
    [InlineData("identical")]
    [InlineData("unversioned")]
    [InlineData("mixed")]
    public void RegistrationConflicts_AreLogicalGroupsWithAllOrigins(string scenario)
    {
        var root = Origin("Root");
        var second = Origin("Second");
        var third = Origin("Third");
        string[] versions = scenario == "unversioned" ? [] : ["a", "b"];
        var result = Aggregate(root,
            new(root, Contribution(Resource("R", versions))),
            new(second, Contribution(Resource("R", scenario == "mixed" ? [] : versions))),
            new(third, Contribution(Resource("R", versions))));
        Assert.Null(result.Model);
        var conflicts = result.Diagnostics.Where(value => value.Diagnostic.Code == TypeGenDiagnosticCodes.DuplicateResourceName).ToArray();
        Assert.Equal(scenario == "unversioned" ? 1 : scenario == "mixed" ? 3 : 2, conflicts.Length);
        Assert.All(conflicts, conflict => Assert.True(conflict.Related.Length >= 1));
        Assert.Equal(3, conflicts.SelectMany(value => value.Related.Prepend(value.Primary)).Select(value => value.Origin).Distinct().Count());
    }

    [Fact]
    public void IndependentMetadataRegistrationAndConfigurationErrors_AreReportedTogether()
    {
        var root = Origin("Root");
        var child = Origin("Child");
        var error = new TypeGenDiagnostic("TG1501", TypeGenDiagnosticSeverity.Error, "Configuration failed.", null);
        var contribution = Contribution(Resource("R", ["v"])) with { ConfigurationCandidates = [new("Bad", null, null, [error])] };
        var result = TypeGenerationContributionAggregator.Aggregate(root,
            [new(root, contribution), new(child, Contribution(Resource("R", ["v"])))], new("", ""));
        Assert.Null(result.Model);
        Assert.Contains(result.Diagnostics, value => value.Diagnostic.Code == TypeGenDiagnosticCodes.InvalidExtensionName);
        Assert.Contains(result.Diagnostics, value => value.Diagnostic.Code == TypeGenDiagnosticCodes.InvalidExtensionVersion);
        Assert.Contains(result.Diagnostics, value => value.Diagnostic.Code == TypeGenDiagnosticCodes.DuplicateResourceName);
        Assert.Contains(result.Diagnostics, value => ReferenceEquals(value.Diagnostic, error));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    public void RootConfiguration_ResolvesCardinalityBeforeReplayingCandidates(int count, bool failed)
    {
        var root = Origin("Root");
        var schema = Object("Config", Property("setting"));
        var message = new TypeGenDiagnostic("TG1501", failed ? TypeGenDiagnosticSeverity.Error : TypeGenDiagnosticSeverity.Warning, "Stored diagnostic.", null);
        var candidates = Enumerable.Range(0, count).Select(index => new TypeGenerationConfigurationCandidate("Config" + index, null, failed ? null : schema, [message])).ToImmutableArray();
        var result = Aggregate(root, new OriginatedProjectContribution(root, Contribution() with { ConfigurationCandidates = candidates }));
        if (count > 1)
        {
            Assert.Null(result.Model);
            Assert.Single(result.Diagnostics);
            Assert.Equal(TypeGenDiagnosticCodes.MultipleConfigurations, result.Diagnostics[0].Diagnostic.Code);
            Assert.Single(result.Diagnostics[0].Related);
            if (failed)
            {
                var mixed = Aggregate(root, new OriginatedProjectContribution(root,
                    Contribution() with { ConfigurationCandidates = [candidates[0], new("Valid", null, schema, [])] }));
                Assert.Null(mixed.Model);
                Assert.Equal(TypeGenDiagnosticCodes.MultipleConfigurations, Assert.Single(mixed.Diagnostics).Diagnostic.Code);
                Assert.Single(mixed.Diagnostics[0].Related);
            }
        }
        else if (count == 1 && failed)
        {
            Assert.Null(result.Model);
            Assert.Same(message, Assert.Single(result.Diagnostics).Diagnostic);
        }
        else
        {
            Assert.NotNull(result.Model);
            Assert.Same(count == 0 ? null : schema, result.Model.Configuration);
        }
    }

    [Fact]
    public void DependencyConfigurations_AreWarningsNotFallbacksOrOutputRoots()
    {
        var root = Origin("Root");
        var child = Origin("Child");
        var failure = new TypeGenDiagnostic("TG1501", TypeGenDiagnosticSeverity.Error, "Must not replay.", null);
        var dependencies = Contribution(Resource("R")) with
        {
            ConfigurationCandidates = [new("Valid", null, Object("IgnoredOnly", Property("hidden")), []), new("Failed", null, null, [failure])],
        };
        var result = Aggregate(root, new(root, Contribution()), new(child, dependencies));
        Assert.NotNull(result.Model);
        Assert.Null(result.Model.Configuration);
        Assert.Equal(2, result.Diagnostics.Length);
        Assert.All(result.Diagnostics, value => Assert.Equal(TypeGenDiagnosticCodes.IgnoredDependencyConfiguration, value.Diagnostic.Code));
        var package = new TypeGenerationPackageGenerator().Generate(result.Model).Package!;
        using var types = JsonDocument.Parse(package.TypesJson.AsMemory());
        Assert.DoesNotContain(types.RootElement.EnumerateArray(), value => value.TryGetProperty("name", out var name) && name.GetString() == "IgnoredOnly");
    }

    [Fact]
    public void ProvenanceAndRelatedErrors_AreStableWithoutSourceFiles()
    {
        var path = Path.Combine(Path.GetTempPath(), "missing-model.cs");
        var firstLocation = new SourceLocation { FilePath = path, Start = 4, Length = 2 };
        var secondLocation = firstLocation with { };
        var first = LocatedOrigin("Same", firstLocation, "net10.0", Path.Combine(Path.GetTempPath(), "mapped.cs"));
        var second = LocatedOrigin("Same", secondLocation, "netstandard2.0", path);
        var locationless = Origin("AAA");
        var thirdLocation = firstLocation with { };
        var third = LocatedOrigin("ZZZ", thirdLocation, "net10.0", path);
        var inputs = new[] { new OriginatedProjectContribution(first, Contribution(Resource("R", ["v"], location: firstLocation))),
            new OriginatedProjectContribution(second, Contribution(Resource("R", ["v"], location: secondLocation))),
            new OriginatedProjectContribution(locationless, Contribution(Resource("R", ["v"]))),
            new OriginatedProjectContribution(third, Contribution(Resource("R", ["v"], location: thirdLocation))) };
        var left = Aggregate(first, inputs);
        var right = Aggregate(first, inputs.Reverse().ToArray());
        var firstDiagnostic = Assert.Single(left.Diagnostics);
        Assert.Same(first, firstDiagnostic.Primary.Origin);
        var events = RootDiagnosticReporter.Render(firstDiagnostic);
        Assert.Equal(3, events.Length);
        Assert.Equal(50, events[0].StartLine);
        Assert.Contains("net10.0", events[0].Message);
        Assert.Contains("netstandard2.0", events[0].Message);
        Assert.Contains("AAA", events[0].Message);
        Assert.Equal(events.ToArray(), RootDiagnosticReporter.Render(Assert.Single(right.Diagnostics)).ToArray());
    }

    [Fact]
    public void RelativeAndLocationlessDiagnostics_KeepProducerContextWithoutInventedLines()
    {
        var location = new SourceLocation { FilePath = "relative.cs", Start = 3, Length = 2 };
        var origin = LocatedOrigin("Producer", location, "net10.0", "virtual.cs");
        var diagnostic = new TypeGenerationAggregateDiagnostic(new("TG1501", TypeGenDiagnosticSeverity.Error, "Error.", location), new(origin, location), []);
        var rendered = Assert.Single(RootDiagnosticReporter.Render(diagnostic));
        Assert.Equal(origin.Project, rendered.File);
        Assert.Equal(0, rendered.StartLine);
        Assert.Contains("virtual.cs(50,2)", rendered.Message);
        Assert.Contains(origin.Project, rendered.Message);
    }

    [Fact]
    public void BackendSyntheticNode_UsesNearestLocationAndOwningProducer()
    {
        var location = new SourceLocation { FilePath = Path.Combine(Path.GetTempPath(), "member.cs"), Start = 0, Length = 1 };
        var owner = LocatedOrigin("Dependency", location, "netstandard2.0", location.FilePath!);
        var root = Origin("Root");
        var broken = Resource("R", ["v"], Object("Body", Property("items",
            new ArrayTypeDefinition { ItemType = new IntegerTypeDefinition { MinValue = 5, MaxValue = 1 } }) with { SourceLocation = location }));
        var model = new ExtensionTypeSemanticModel { Name = "Example", Version = "1", ResourceTypes = [broken] };
        var provenance = new TypeGenerationAggregationProvenance(root, [new(root, Contribution()), new(owner, Contribution(broken))]);
        var contexts = new Dictionary<TypeGenDiagnostic, TypeGenerationBackendDiagnosticContext>(ReferenceEqualityComparer.Instance);
        var result = new TypeGenerationPackageGenerator().GenerateWithContext(model, default, (diagnostic, context) => contexts.Add(diagnostic, context));
        Assert.False(result.Succeeded);
        var error = Assert.Single(result.Diagnostics);
        var associated = provenance.Associate(error, contexts[error]);
        Assert.Same(owner, associated.Primary.Origin);
        Assert.Same(location, associated.Primary.Location);
        Assert.Contains("items[]", associated.Primary.Subject);
        Assert.Equal(50, Assert.Single(RootDiagnosticReporter.Render(associated)).StartLine);
    }

    [Fact]
    public void BackendSharedNodes_RetainEachResourceOccurrence()
    {
        var root = Origin("Root");
        var first = Origin("First");
        var second = Origin("Second");
        var body = Object("Shared", Property("broken", new IntegerTypeDefinition { MinValue = 2, MaxValue = 1 }));
        var left = Resource("Left", ["v"], body);
        var right = Resource("Right", ["v"], body);
        var provenance = new TypeGenerationAggregationProvenance(root, [new(root, Contribution()), new(first, Contribution(left)), new(second, Contribution(right))]);
        var contexts = new Dictionary<TypeGenDiagnostic, TypeGenerationBackendDiagnosticContext>(ReferenceEqualityComparer.Instance);
        var result = new TypeGenerationPackageGenerator().GenerateWithContext(
            new() { Name = "Example", Version = "1", ResourceTypes = [left, right] }, default, (diagnostic, context) => contexts.Add(diagnostic, context));
        Assert.False(result.Succeeded);
        Assert.Equal(2, result.Diagnostics.Length);
        Assert.Equal(new[] { first, second }.OrderBy(value => value.Project),
            result.Diagnostics.Select(value => provenance.Associate(value, contexts[value]).Primary.Origin).OrderBy(value => value.Project));
    }

    [Fact]
    public async Task StandaloneAndSingleContribution_UseTheSameSemanticAssembly()
    {
        var compilation = RoslynCompilationFactory.Create("""
            using Azure.Deployments.Extensibility.TypeGeneration.Attributes;
            [ResourceType("R", "v1")] public class R { public string Value { get; set; } = ""; }
            [BicepConfiguration] public class Settings { public bool Enabled { get; set; } }
            """);
        var frontend = new TypeGenerationFrontend();
        var standalone = frontend.Build(compilation, new("Example", "1"));
        var contribution = frontend.ExtractContribution(compilation).Contribution!;
        var origin = new TypeGenerationContributionOrigin("Standalone", null, null, null, null, null, contribution.SourceProvenance);
        var combined = TypeGenerationContributionAggregator.Aggregate(origin, [new(origin, contribution)], new("Example", "1"));
        var generator = new TypeGenerationPackageGenerator();
        var expected = generator.Generate(standalone.Model!).Package!.ArchiveBytes.ToArray();
        Assert.Equal(expected, generator.Generate(combined.Model!).Package!.ArchiveBytes.ToArray());
        using var fixture = new RootArtifactFixture();
        var descriptor = fixture.Emit("Root", contribution, sourceCompilation: compilation);
        var formal = await new RootPackageGenerationService().GenerateAsync(new(descriptor.BuildInstance,
            new(descriptor, [descriptor]), ProducerVersion, false, new("Example", "1"), Output(descriptor), true));
        Assert.True(formal.Succeeded, string.Join("\n", formal.Diagnostics.Select(value => value.Diagnostic.Message)));
        Assert.Equal(expected, File.ReadAllBytes(formal.PackagePath!));
    }

    private static TypeGenerationAggregationResult Aggregate(TypeGenerationContributionOrigin root, params OriginatedProjectContribution[] values) =>
        TypeGenerationContributionAggregator.Aggregate(root, values.ToImmutableArray(), new("Example", "1"));
    private static TypeGenerationContributionOrigin Origin(string name) =>
        new(Path.Combine(Path.GetTempPath(), name + ".csproj"), "net10.0", "Release", "AnyCPU", null, "sha256:" + new string('0', 64), TypeGenerationSourceProvenance.Empty);
    private static TypeGenerationContributionOrigin LocatedOrigin(string name, SourceLocation location, string framework, string mappedPath)
    {
        var file = new TypeGenerationSourceFile(location.FilePath!, null);
        var sources = new TypeGenerationSourceProvenance(
            ImmutableDictionary.Create<SourceLocation, TypeGenerationSourceEntry>(ReferenceEqualityComparer.Instance)
                .Add(location, new(file, new(location.FilePath!, 1, 1, 1, 3), new(mappedPath, 50, 2, 50, 4))),
            ImmutableDictionary.Create<TypeGenDiagnostic, ImmutableArray<SourceLocation>>(ReferenceEqualityComparer.Instance));
        return new(Path.Combine(Path.GetTempPath(), name + ".csproj"), framework, "Release", "AnyCPU", null, "sha256:" + new string('0', 64), sources);
    }
}
