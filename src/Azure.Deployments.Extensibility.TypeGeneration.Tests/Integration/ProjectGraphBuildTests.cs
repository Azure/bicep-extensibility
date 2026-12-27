// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Text.Json;
using System.Xml.Linq;
using Azure.Deployments.Extensibility.TypeGeneration.Tests.Support;
using Xunit;
using static Azure.Deployments.Extensibility.TypeGeneration.Tests.Support.ProjectGraphFixture;
using static Azure.Deployments.Extensibility.TypeGeneration.Tests.Support.TypePackageTestReader;

namespace Azure.Deployments.Extensibility.TypeGeneration.Tests.Integration;

[Trait("Category", "Integration")]
public class ProjectGraphBuildTests(ProductionPackageFixture fixture) : IClassFixture<ProductionPackageFixture>
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task LinearGraph_ForwardsOriginalDescriptorsWithoutExtraCompilation(bool disableTransitive, bool explicitShared)
    {
        var graph = new ProjectGraphFixture(fixture);
        var root = graph.Create("Extension", resource: "Database");
        var storage = graph.Create("Storage", resource: "Repository");
        var utilities = graph.Create("Utilities", authoring: false);
        var shared = graph.Create("Shared", resource: "SharedResource");
        Reference(root, storage); Reference(storage, utilities); Reference(utilities, shared);
        if (explicitShared) { Reference(root, shared); }
        graph.UseSharedBuildPackage(root, storage, utilities, shared);
        Root(root);
        if (disableTransitive)
        {
            foreach (var project in new[] { root, storage, utilities, shared }) { Settings(project, ("DisableTransitiveProjectReferences", "true")); }
        }
        else
        {
            Source(storage, """
                using Azure.Deployments.Extensibility.TypeGeneration.Attributes;
                namespace Storage;
                [ResourceType("Repository", "v1")] public class Model { public Shared.Model? Data { get; set; } }
                """);
        }
        await fixture.RestoreAsync(root);
        var first = await fixture.BuildAsync(root);
        first.Passed();
        Assert.Equal(4, first.Count("Csc"));
        AssertClosure(first, root, [root, storage, utilities, shared], ["Database@v1", "Repository@v1", "SharedResource@v1"]);
        if (!disableTransitive) { AssertNestedValue(first, root, "Repository@v1", "data", "value"); }
        Assert.Equal(explicitShared ? 4 : 3, first.Count("BicepTypeGenerationValidateChildResponse"));
        foreach (var observation in Observe(first, "Response"))
        {
            Assert.Equal(observation.Project, observation.Items[0].Metadata["ProjectPath"]);
            foreach (var item in observation.Items)
            {
                var producer = Assert.Single(Observe(first, "Build", item.Metadata["ProjectPath"]));
                var original = Assert.Single(producer.Items);
                Assert.Equal(original.ItemSpec, item.ItemSpec);
                foreach (var field in DescriptorFields) { Assert.Equal(original.Metadata[field], item.Metadata[field]); }
            }
        }
        var output = Assert.Single(RootResult(first, root).Packages);
        var time = File.GetLastWriteTimeUtc(output);
        var repeated = await fixture.BuildAsync(root);
        repeated.Passed();
        Assert.Equal(0, repeated.Count("Csc"));
        Assert.Equal(4, repeated.Count("BicepTypeGenerationVerifyContribution"));
        Assert.Equal(4, repeated.Count("BicepTypeGenerationCombineArtifacts"));
        AssertClosure(repeated, root, [root, storage, utilities, shared], ["Database@v1", "Repository@v1", "SharedResource@v1"]);
        Assert.Equal(time, File.GetLastWriteTimeUtc(output));
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(4, false)]
    [InlineData(1, true)]
    [InlineData(4, true)]
    public async Task DiamondGraph_QueriesCompletedInstancesAndDeduplicatesTheSharedProducer(int workers, bool emptyShared)
    {
        var graph = new ProjectGraphFixture(fixture);
        var root = graph.Create("Extension", resource: "RootResource");
        var storage = graph.Create("Storage", resource: "Storage");
        var database = graph.Create("Database", resource: "Database");
        var shared = graph.Create("Shared", resource: emptyShared ? null : "SharedResource");
        Reference(root, storage); Reference(root, database); Reference(storage, shared); Reference(database, shared);
        Root(root);
        await fixture.RestoreAsync(root);
        var result = await fixture.BuildAsync(root, "Build", "-m:" + workers);
        result.Passed();
        Assert.Equal(4, result.Count("Csc"));
        Assert.Equal(4, result.Count("BicepTypeGenerationValidateChildResponse"));
        Assert.Equal(4, result.Count("BicepTypeGenerationCombineArtifacts"));
        AssertClosure(result, root, [root, storage, database, shared], emptyShared
            ? ["RootResource@v1", "Storage@v1", "Database@v1"] : ["RootResource@v1", "Storage@v1", "Database@v1", "SharedResource@v1"]);
        AssertSameRequests(result);
        Assert.Contains(result.Evidence.GetProperty("SkippedEvents").EnumerateArray(), value =>
            value.GetProperty("Name").GetString() == "GetBicepTypeGenerationContributionArtifacts" &&
            value.GetProperty("Project").GetString() == shared && value.GetProperty("Reason").GetString() == "PreviouslyBuiltSuccessfully");
        var compilerNodes = result.Evidence.GetProperty("TaskEvents").EnumerateArray()
            .Where(value => value.GetProperty("Name").GetString() == "Csc").Select(value => value.GetProperty("Node").GetInt32()).Distinct().ToArray();
        if (workers > 1)
        {
            Assert.True(compilerNodes.Length > 1, "The multiple-worker fixture must actually compile on different nodes.");
            var responses = result.Evidence.GetProperty("QueryReturns").EnumerateArray().ToArray();
            Assert.Contains(responses.Where(value => value.GetProperty("Name").GetString() == "QueryBicepTypeGenerationDirectReferenceArtifacts"), request =>
            {
                var first = request.GetProperty("Items")[0].GetProperty("Metadata");
                var response = Assert.Single(responses, value =>
                    value.GetProperty("Name").GetString() == "GetBicepTypeGenerationContributionArtifacts" &&
                    value.GetProperty("Project").GetString() == first.GetProperty("ProjectPath").GetString());
                return request.GetProperty("Node").GetInt32() != response.GetProperty("Node").GetInt32();
            });
        }
        else { Assert.Single(compilerNodes); }
    }

    [Fact]
    public async Task FrameworkDiamond_PreservesBothSelectedInnerBuildsAndReportsTheirConflict()
    {
        var graph = new ProjectGraphFixture(fixture);
        var root = graph.Create("Extension");
        var modern = graph.Create("Modern");
        var legacy = graph.Create("Legacy", "netstandard2.0");
        var shared = graph.Create("Shared", "net10.0;netstandard2.0");
        Source(shared, """
            using Azure.Deployments.Extensibility.TypeGeneration.Attributes;
            namespace Shared;
            #if NET10_0
            [ResourceType("SharedModern", "v1")]
            #else
            [ResourceType("SharedLegacy", "v1")]
            #endif
            public class Model { public string? Value { get; set; } }
            """);
        Reference(root, modern); Reference(root, legacy); Reference(modern, shared); Reference(legacy, shared);
        Root(root);
        await fixture.RestoreAsync(root);
        var first = await fixture.BuildAsync(root, "Build", "-p:TargetFramework=net10.0", "-m:4");
        first.Passed();
        Assert.Equal(5, first.Count("Csc"));
        Assert.Equal(4, first.Count("BicepTypeGenerationValidateChildResponse"));
        AssertClosure(first, root, [root, modern, legacy, shared, shared], ["SharedModern@v1", "SharedLegacy@v1"]);
        var variants = RootResult(first, root).Items.Where(item => item.Metadata["ProjectPath"] == shared).ToArray();
        Assert.Equal(["net10.0", "netstandard2.0"], variants.Select(item => item.Metadata["TargetFramework"]).Order(StringComparer.Ordinal));
        foreach (var field in new[] { "CarrierPath", "ImplementationAssemblyPath", "ProducerContextPath", "PendingMarkerPath", "BuildVariantKey" })
        { Assert.Equal(2, variants.Select(item => item.Metadata[field]).Distinct().Count()); }
        Assert.False(Assert.Single(Observe(first, "Query", legacy)).Globals.ContainsKey("TargetFramework"));
        var package = Assert.Single(RootResult(first, root).Packages);
        var before = Snapshot(package);
        Source(shared, Resource("Shared", "SharedResource"));
        var failed = await fixture.BuildAsync(root, "Build", "-p:TargetFramework=net10.0", "-m:4");
        AssertFailed(failed, root, package, before, "TG1204");
        Assert.Contains("net10.0", failed.Log);
        Assert.Contains("netstandard2.0", failed.Log);
        Assert.Equal(5, failed.Count("BicepTypeGenerationVerifyContribution"));
        Assert.Equal(1, failed.Count("BicepTypeGenerationGeneratePackage"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PropertyVariants_PreserveNormalRequestsAndPerEdgeBatches(bool directEdges)
    {
        var graph = new ProjectGraphFixture(fixture);
        var root = graph.Create("Extension", resource: "RootResource");
        var shared = graph.Create("Shared");
        var leaf = graph.Create("Leaf", resource: "LeafResource");
        ConfigureVariants(shared);
        Settings(leaf, ("LeafLane", "Default"), ("IntermediateOutputPath", @"obj\$(LeafLane)\$(Configuration)\"),
            ("OutputPath", @"bin\$(LeafLane)\$(Configuration)\"));
        Reference(shared, leaf, ("GlobalPropertiesToRemove", "SchemaFlavor;EdgeTag;EmptyProbe;DropMe;RemoveMe;"),
            ("AdditionalProperties", "LeafLane=Selected"), ("SetPlatform", "Platform=AnyCPU"));
        var firstParent = directEdges ? root : graph.Create("Storage", resource: "Storage");
        var secondParent = directEdges ? root : graph.Create("Database", resource: "Database");
        if (!directEdges) { Reference(root, firstParent); Reference(root, secondParent); }
        Reference(firstParent, shared, ("Properties", "Configuration=Release;Platform=AnyCPU"),
            ("AdditionalProperties", "SchemaFlavor=Public;EdgeTag=one;EmptyProbe="), ("UndefineProperties", "DropMe"), ("GlobalPropertiesToRemove", "RemoveMe;"));
        Reference(secondParent, shared, ("SetConfiguration", "Configuration=Release"), ("SetPlatform", "Platform=AnyCPU"),
            ("AdditionalProperties", "SchemaFlavor=Internal;EdgeTag=two"), ("UndefineProperties", "DropMe"), ("GlobalPropertiesToRemove", "RemoveMe;"));
        Root(root);
        Settings(root, ("_GlobalPropertiesToRemoveFromProjectReferences", "$(_GlobalPropertiesToRemoveFromProjectReferences);RemoveCommon"));
        await fixture.RestoreAsync(root);
        var result = await fixture.BuildAsync(root, "Build", "-m:4", "-p:DropMe=parent", "-p:RemoveMe=parent", "-p:RemoveCommon=parent",
            "-p:PassOutputPathToReferencedProjects=false", "-p:OutputPath=" + Path.Combine(Path.GetDirectoryName(root)!, "parent-output") + Path.DirectorySeparatorChar);
        result.Passed();
        AssertClosure(result, root, directEdges ? [root, shared, shared, leaf] : [root, firstParent, secondParent, shared, shared, leaf],
            directEdges ? ["RootResource@v1", "SharedPublic@v1", "SharedInternal@v1", "LeafResource@v1"] :
                ["RootResource@v1", "Storage@v1", "Database@v1", "SharedPublic@v1", "SharedInternal@v1", "LeafResource@v1"]);
        var variants = Observe(result, "Query", shared);
        Assert.Equal(2, variants.Length);
        Assert.Equal(2, variants.Select(value => value.Variant).Distinct().Count());
        Assert.All(variants, value =>
        {
            Assert.False(value.Globals.ContainsKey("DropMe"));
            Assert.False(value.Globals.ContainsKey("RemoveMe"));
            Assert.False(value.Globals.ContainsKey("RemoveCommon"));
            Assert.False(value.Globals.ContainsKey("OutputPath"));
        });
        Assert.True(Assert.Single(variants, value => value.Globals["SchemaFlavor"] == "Public").Globals.TryGetValue("EmptyProbe", out var empty));
        Assert.Equal("", empty);
        Assert.False(Assert.Single(variants, value => value.Globals["SchemaFlavor"] == "Internal").Globals.ContainsKey("EmptyProbe"));
        Assert.Contains(Assert.Single(Observe(result, "Selected", root)).Items,
            item => item.Metadata["BicepTypeGenerationEffectiveRemoveProperties"].Contains("OutputPath", StringComparison.Ordinal));
        if (directEdges)
        {
            var batches = result.Evidence.GetProperty("ChildParameters").EnumerateArray()
                .Where(value => value.GetProperty("Project").GetString() == root)
                .GroupBy(value => value.GetProperty("Context").GetString()).ToArray();
            Assert.Equal(2, batches.Length);
            Assert.All(batches, batch =>
            {
                var reference = Assert.Single(Assert.Single(batch, value => value.GetProperty("Parameter").GetString() == "Reference")
                    .GetProperty("Items").Deserialize<GraphItem[]>()!);
                var items = Assert.Single(batch, value => value.GetProperty("Parameter").GetString() == "ChildArtifacts")
                    .GetProperty("Items").Deserialize<GraphItem[]>()!;
                Assert.Equal(2, items.Length);
                Assert.Equal(shared, items[0].Metadata["ProjectPath"]);
                Assert.Equal(leaf, items[1].Metadata["ProjectPath"]);
                var flavor = reference.Metadata["AdditionalProperties"].Contains("SchemaFlavor=Public", StringComparison.Ordinal) ? "Public" : "Internal";
                Assert.Equal(Assert.Single(variants, value => value.Globals["SchemaFlavor"] == flavor).Variant, items[0].Metadata["BuildVariantKey"]);
            });
        }
    }

    [Fact]
    public async Task VersionedGraph_SelectsOnlyRootConfigurationAndPreservesThePackageOnOverlap()
    {
        var graph = new ProjectGraphFixture(fixture);
        var root = graph.Create("Extension");
        var storage = graph.Create("Storage");
        var database = graph.Create("Database", resource: "Database");
        var shared = graph.Create("Shared", authoring: false);
        Reference(root, storage); Reference(root, database); Reference(storage, shared); Reference(database, shared);
        Root(root);
        var rootSource = """
            using Azure.Bicep.Types.Concrete;
            using Azure.Deployments.Extensibility.TypeGeneration.Attributes;
            namespace Extension;
            [ResourceType("Repository", "v3")] public class Repository
            {
                [TypeProperty("Name", ObjectTypePropertyFlags.Required | ObjectTypePropertyFlags.Identifier)]
                public string Name { get; set; } = "";
                public string? Visibility { get; set; }
            }
            [BicepConfiguration] public class Configuration { public string? Organization { get; set; } }
            """;
        Source(root, rootSource);
        Source(storage, """
            using Azure.Bicep.Types.Concrete;
            using Azure.Deployments.Extensibility.TypeGeneration.Attributes;
            namespace Storage;
            [ResourceType("Repository", ApiVersions = new[] { "v1", "v2" })] public class Repository
            {
                [TypeProperty("Name", ObjectTypePropertyFlags.Required | ObjectTypePropertyFlags.Identifier)]
                public string Name { get; set; } = "";
                public string? Description { get; set; }
            }
            [BicepConfiguration] public class BadConfiguration
            { public System.Collections.Generic.Dictionary<int, string>? Broken { get; set; } }
            """);
        Source(database, """
            using Azure.Bicep.Types.Concrete;
            using Azure.Deployments.Extensibility.TypeGeneration.Attributes;
            namespace Database;
            [ResourceType("Database", "v1")] public class Database
            {
                [TypeProperty("Name", ObjectTypePropertyFlags.Required | ObjectTypePropertyFlags.Identifier)]
                public string Name { get; set; } = "";
            }
            """);
        await fixture.RestoreAsync(root);
        var first = await fixture.BuildAsync(root);
        first.Passed();
        AssertClosure(first, root, [root, storage, database, shared], ["Database@v1", "Repository@v1", "Repository@v2", "Repository@v3"]);
        Assert.Contains("warning TG1602", first.Log);
        Assert.DoesNotContain("error TG1503", first.Log);
        var package = Assert.Single(RootResult(first, root).Packages);
        var (index, types) = ReadArchive(package);
        foreach (var version in new[] { "v1", "v2", "v3" })
        {
            var definition = Resolve(index.GetProperty("resources").GetProperty("Repository@" + version), types, crossFile: true);
            var properties = Resolve(definition.GetProperty("body"), types).GetProperty("properties");
            Assert.Equal(17, properties.GetProperty("name").GetProperty("flags").GetInt32());
            Assert.True(properties.TryGetProperty(version == "v3" ? "visibility" : "description", out _));
            Assert.False(properties.TryGetProperty(version == "v3" ? "description" : "visibility", out _));
        }
        var configuration = Resolve(index.GetProperty("settings").GetProperty("configurationType"), types, crossFile: true);
        Assert.Equal("organization", Assert.Single(configuration.GetProperty("properties").EnumerateObject()).Name);
        var databaseType = Resolve(index.GetProperty("resources").GetProperty("Database@v1"), types, crossFile: true);
        Assert.Equal(17, Resolve(databaseType.GetProperty("body"), types).GetProperty("properties").GetProperty("name").GetProperty("flags").GetInt32());
        var before = Snapshot(package);
        Source(root, rootSource.Replace("[ResourceType(\"Repository\", \"v3\")]", "[ResourceType(\"Repository\", ApiVersions = new[] { \"v2\", \"v3\" })]"));
        var failed = await fixture.BuildAsync(root);
        AssertFailed(failed, root, package, before, "TG1204");
        Assert.Equal(4, failed.Count("BicepTypeGenerationVerifyContribution"));
        Assert.Equal(1, failed.Count("BicepTypeGenerationGeneratePackage"));
    }

    private static void ConfigureVariants(string project)
    {
        Settings(project, ("SchemaFlavor", "Default"), ("IntermediateOutputPath", @"obj\$(SchemaFlavor)\$(Configuration)\"),
            ("OutputPath", @"bin\$(SchemaFlavor)\$(Configuration)\"));
        var path = Path.Combine(Path.GetDirectoryName(project)!, "Settings.props");
        var document = XDocument.Load(path);
        foreach (var flavor in new[] { "Public", "Internal" })
        {
            document.Root!.Add(new XElement("PropertyGroup", new XAttribute("Condition", $"'$(SchemaFlavor)' == '{flavor}'"),
                new XElement("DefineConstants", "$(DefineConstants);" + flavor.ToUpperInvariant())));
        }
        document.Save(path);
        Source(project, """
            using Azure.Deployments.Extensibility.TypeGeneration.Attributes;
            namespace Shared;
            #if PUBLIC
            [ResourceType("SharedPublic", "v1")]
            #elif INTERNAL
            [ResourceType("SharedInternal", "v1")]
            #endif
            public class Model { public string? Value { get; set; } }
            """);
    }

    [Fact]
    public async Task RootOnly_UsesTypesFromAnUnconfiguredProjectButRecursiveDiscoveryRejectsIt()
    {
        var graph = new ProjectGraphFixture(fixture);
        var root = graph.Create("Extension");
        var child = graph.Create("Unconfigured", resource: "HiddenResource");
        var utilities = graph.Create("Utilities", authoring: false);
        var shared = graph.Create("Shared", resource: "HiddenShared");
        RemoveBuildPackage(child);
        RemoveBuildPackage(utilities);
        RemoveBuildPackage(shared);
        Reference(child, utilities); Reference(utilities, shared);
        Source(root, """
            using Azure.Deployments.Extensibility.TypeGeneration.Attributes;
            namespace Extension;
            [ResourceType("Visible", "v1")] public class Model { public Unconfigured.Model? Data { get; set; } }
            """);
        Reference(root, child); Root(root, recursive: false);
        await fixture.RestoreAsync(root);
        var first = await fixture.BuildAsync(root);
        first.Passed();
        AssertClosure(first, root, [root], ["Visible@v1"]);
        Assert.Equal(0, first.Count("BicepTypeGenerationSelectDirectReferences"));
        Assert.Equal(0, first.Count("BicepTypeGenerationCombineArtifacts"));
        Assert.Equal(4, first.Count("Csc"));
        AssertNestedValue(first, root, "Visible@v1", "data", "value");
        var package = Assert.Single(RootResult(first, root).Packages);
        var before = Snapshot(package);
        Root(root);
        var failed = await fixture.BuildAsync(root);
        AssertFailed(failed, root, package, before, "MSB4057");
        Assert.Contains("directly reference the same Bicep.TypeGeneration.Build package", failed.Log);
    }

    [Fact]
    public async Task MissingIntermediate_CannotBeSkippedToFindItsConfiguredDescendant()
    {
        var graph = new ProjectGraphFixture(fixture);
        var root = graph.Create("Extension", resource: "RootResource");
        var bridge = graph.Create("Bridge", authoring: false);
        var leaf = graph.Create("Leaf", resource: "LeafResource");
        Reference(root, bridge); Reference(bridge, leaf); Root(root);
        await fixture.RestoreAsync(root);
        var first = await fixture.BuildAsync(root);
        first.Passed();
        var package = Assert.Single(RootResult(first, root).Packages);
        var before = Snapshot(package);
        RemoveBuildPackage(bridge);
        await fixture.RestoreAsync(root);
        var failed = await fixture.BuildAsync(root);
        AssertFailed(failed, root, package, before, "MSB4057");
        Assert.Contains(bridge, failed.Log);
        Assert.Empty(Observe(failed, "Query", leaf));
    }

    [Theory]
    [InlineData("BuildReference")]
    [InlineData("BuildProjectReferences")]
    [InlineData("no-dependencies")]
    public async Task SuppressedDependencyBuilds_DoNotAuthorizeOldArtifacts(string mode)
    {
        var (root, child) = TwoProjects();
        await fixture.RestoreAsync(root);
        var first = await fixture.BuildAsync(root);
        first.Passed();
        var package = Assert.Single(RootResult(first, root).Packages);
        var before = Snapshot(package);
        if (mode == "BuildReference")
        {
            var document = XDocument.Load(root);
            document.Descendants("ProjectReference").Single().SetElementValue("BuildReference", "false");
            document.Save(root);
        }
        var failed = mode == "no-dependencies" ? await fixture.DotnetBuildAsync(root, "--no-restore", "--no-dependencies") :
            await fixture.BuildAsync(root, "Build", mode == "BuildProjectReferences" ? ["-p:BuildProjectReferences=false"] : []);
        AssertFailed(failed, root, package, before, "TG3101");
        Assert.Equal(0, Tasks(failed, "BicepTypeGenerationVerifyContribution", child));
        Assert.Equal(0, failed.Count("BicepTypeGenerationGeneratePackage"));
        Assert.Empty(Observe(failed, "Query", child));
    }

    [Theory]
    [InlineData("GetBicepTypeGenerationContributionArtifacts")]
    [InlineData("GetBicepTypeGenerationLocalContributionArtifact")]
    public async Task FreshGraphQueries_CannotRecreateThePriorSession(string target)
    {
        var (root, _) = TwoProjects();
        await fixture.RestoreAsync(root);
        var first = await fixture.BuildAsync(root);
        first.Passed();
        var package = Assert.Single(RootResult(first, root).Packages);
        var before = Snapshot(package);
        var failed = await fixture.BuildAsync(root, target);
        AssertFailed(failed, root, package, before, "No current normal Build completion");
        foreach (var task in new[] { "Csc", "BicepTypeGenerationVerifyContribution", "BicepTypeGenerationCompleteProjectBuild",
            "BicepTypeGenerationCaptureDirectReferences", "BicepTypeGenerationCaptureReferenceRequests" }) { Assert.Equal(0, failed.Count(task)); }
    }

    [Theory]
    [InlineData("VerifyBicepTypeGenerationContribution")]
    [InlineData("CompleteBicepTypeGenerationProjectBuild")]
    public async Task RequiredLateChildFailures_StopTheParentBeforeCollection(string after)
    {
        var (root, child) = TwoProjects();
        await fixture.RestoreAsync(root);
        var first = await fixture.BuildAsync(root);
        first.Passed();
        var package = Assert.Single(RootResult(first, root).Packages);
        var before = Snapshot(package);
        Hook(child, "FailChildForTest", "AfterTargets", after, new XElement("Error", new XAttribute("Text", "TEST: required late child failure.")));
        var failed = await fixture.BuildAsync(root);
        AssertFailed(failed, root, package, before, "TEST: required late child failure.");
        Assert.Equal(1, Tasks(failed, "BicepTypeGenerationVerifyContribution", child));
        Assert.Equal(after.StartsWith("Complete", StringComparison.Ordinal) ? 1 : 0, Tasks(failed, "BicepTypeGenerationCompleteProjectBuild", child));
        Assert.Equal(0, failed.Count("BicepTypeGenerationCombineArtifacts"));
        Assert.Equal(0, failed.Count("BicepTypeGenerationGeneratePackage"));
    }

    [Theory]
    [InlineData("CarrierPath")]
    [InlineData("ImplementationAssemblyPath")]
    [InlineData("ProducerContextPath")]
    [InlineData("PendingMarkerPath")]
    public async Task QueryRejectsUnavailableChildArtifacts_WithoutRepair(string field)
    {
        var (root, child) = TwoProjects();
        await fixture.RestoreAsync(root);
        var first = await fixture.BuildAsync(root);
        first.Passed();
        var package = Assert.Single(RootResult(first, root).Packages);
        var before = Snapshot(package);
        var path = Assert.Single(Observe(first, "Build", child)).Items[0].Metadata[field];
        Hook(child, "ChangeAfterCompletion", "AfterTargets", "CompleteBicepTypeGenerationProjectBuild",
            field == "PendingMarkerPath" ? new XElement("WriteLinesToFile", new XAttribute("File", path), new XAttribute("Lines", "unfinished"), new XAttribute("Overwrite", "true"))
                : new XElement("Delete", new XAttribute("Files", path)));
        var failed = await fixture.BuildAsync(root);
        AssertFailed(failed, root, package, before, field == "PendingMarkerPath" ? "TG3102" : "TG3101");
        Assert.Contains(path, failed.Log);
        Assert.Equal(field == "PendingMarkerPath", File.Exists(path));
        Assert.Equal(1, Tasks(failed, "BicepTypeGenerationVerifyContribution", child));
        Assert.Equal(0, failed.Count("BicepTypeGenerationGeneratePackage"));
    }

    [Fact]
    public async Task ChangedDescendant_UpdatesThePackageWhileTheRootCompilerReallySkips()
    {
        var graph = new ProjectGraphFixture(fixture);
        var root = graph.Create("Extension", resource: "RootResource");
        var bridge = graph.Create("Bridge", authoring: false);
        var leaf = graph.Create("Leaf", resource: "LeafResource");
        Reference(root, bridge); Reference(bridge, leaf); Root(root);
        foreach (var project in new[] { root, bridge, leaf }) { Settings(project, ("DisableTransitiveProjectReferences", "true")); }
        await fixture.RestoreAsync(root);
        var first = await fixture.BuildAsync(root);
        first.Passed();
        var original = Assert.Single(Observe(first, "Build", root)).Items[0];
        Source(leaf, Resource("Leaf", "LeafResource", "bool"));
        var changed = await fixture.BuildAsync(root);
        changed.Passed();
        Assert.Equal(0, Tasks(changed, "Csc", root));
        Assert.Equal(1, Tasks(changed, "Csc", leaf));
        Assert.Equal(1, Tasks(changed, "BicepTypeGenerationVerifyContribution", root));
        Assert.Equal(1, Tasks(changed, "BicepTypeGenerationGeneratePackage", root));
        AssertClosure(changed, root, [root, bridge, leaf], ["RootResource@v1", "LeafResource@v1"]);
        var current = Assert.Single(Observe(changed, "Build", root)).Items[0];
        Assert.Equal(original.Metadata["ManifestContentHash"], current.Metadata["ManifestContentHash"]);
        Assert.Equal(original.Metadata["AssemblyMvid"], current.Metadata["AssemblyMvid"]);
        var (index, types) = ReadArchive(Assert.Single(RootResult(changed, root).Packages));
        var resource = Resolve(index.GetProperty("resources").GetProperty("LeafResource@v1"), types, crossFile: true);
        var value = Resolve(resource.GetProperty("body"), types).GetProperty("properties").GetProperty("value").GetProperty("type");
        Assert.Equal("BooleanType", Resolve(value, types).GetProperty("$type").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RemovedOrConditionalEdges_ExcludeOldArtifacts(bool conditional)
    {
        var (root, child) = TwoProjects();
        var document = XDocument.Load(root);
        if (conditional)
        {
            document.Descendants("ProjectReference").Single().SetAttributeValue("Condition", "'$(Configuration)' == 'Release'");
            document.Save(root);
        }
        await fixture.RestoreAsync(root, "-p:Configuration=Release");
        var first = await fixture.BuildAsync(root);
        first.Passed();
        var oldCarrier = Assert.Single(Observe(first, "Build", child)).Items[0].ItemSpec;
        if (!conditional) { document.Descendants("ProjectReference").Single().Remove(); document.Save(root); }
        var configuration = conditional ? "Debug" : "Release";
        await fixture.RestoreAsync(root, "-p:Configuration=" + configuration);
        var changed = await fixture.BuildAsync(root, "Build", "-p:Configuration=" + configuration);
        changed.Passed();
        AssertClosure(changed, root, [root], ["RootResource@v1"]);
        Assert.Empty(Observe(changed, "Query", child));
        Assert.True(File.Exists(oldCarrier));
    }

    [Fact]
    public async Task AChildRoot_KeepsItsOwnPolicyAndDoesNotRegenerateDuringQuery()
    {
        var graph = new ProjectGraphFixture(fixture);
        var root = graph.Create("Extension", resource: "RootResource");
        var child = graph.Create("Child", resource: "ChildResource");
        var leaf = graph.Create("Leaf", resource: "LeafResource");
        Reference(root, child); Reference(child, leaf);
        Root(root); Root(child, recursive: false);
        Settings(child, ("BicepExtensionName", "ChildExtension"), ("BicepExtensionVersion", "2.0"));
        await fixture.RestoreAsync(root);
        var result = await fixture.BuildAsync(root);
        result.Passed();
        AssertClosure(result, root, [root, child, leaf], ["RootResource@v1", "ChildResource@v1", "LeafResource@v1"]);
        AssertClosure(result, child, [child], ["ChildResource@v1"]);
        Assert.Equal(1, Tasks(result, "BicepTypeGenerationGeneratePackage", child));
        Assert.Equal("ChildExtension", ReadArchive(Assert.Single(RootResult(result, child).Packages)).Index.GetProperty("settings").GetProperty("name").GetString());
        Assert.Equal("Contoso", ReadArchive(Assert.Single(RootResult(result, root).Packages)).Index.GetProperty("settings").GetProperty("name").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BuildOrderEdges_AreExcludedUnlessAnotherEligibleRouteExists(bool alternateRoute)
    {
        var graph = new ProjectGraphFixture(fixture);
        var root = graph.Create("Extension", resource: "RootResource");
        var tooling = graph.Create("Tooling", authoring: false);
        var models = graph.Create("ToolModels", resource: "ToolResource");
        RemoveBuildPackage(tooling);
        Reference(root, tooling, ("ReferenceOutputAssembly", "false")); Reference(tooling, models);
        string? storage = null;
        if (alternateRoute)
        {
            storage = graph.Create("Storage", resource: "Storage");
            Reference(root, storage); Reference(storage, models);
        }
        Root(root);
        await fixture.RestoreAsync(root);
        var result = await fixture.BuildAsync(root);
        result.Passed();
        AssertClosure(result, root, alternateRoute ? [root, storage!, models] : [root],
            alternateRoute ? ["RootResource@v1", "Storage@v1", "ToolResource@v1"] : ["RootResource@v1"]);
        Assert.Equal(1, Tasks(result, "Csc", tooling));
        Assert.Equal(1, Tasks(result, "Csc", models));
        Assert.Empty(Observe(result, "Query", tooling));
        Assert.Equal(alternateRoute ? 1 : 0, Observe(result, "Query", models).Length);
    }

    [Fact]
    public async Task BinaryReferences_SupplySchemaTypesButNeverIndependentRegistrations()
    {
        var graph = new ProjectGraphFixture(fixture);
        var binary = graph.Create("Binary", resource: "Hidden");
        RemoveBuildPackage(binary);
        await fixture.RestoreAsync(binary);
        (await fixture.BuildAsync(binary)).Passed();
        var root = graph.Create("Extension");
        Source(root, """
            using Azure.Deployments.Extensibility.TypeGeneration.Attributes;
            namespace Extension;
            [ResourceType("Visible", "v1")] public class Model { public Binary.Model? Data { get; set; } }
            """);
        var document = XDocument.Load(root);
        document.Root!.Add(new XElement("ItemGroup", new XElement("Reference", new XAttribute("Include", "Binary"),
            new XElement("HintPath", Path.Combine(Path.GetDirectoryName(binary)!, "bin", "Release", "net10.0", "Binary.dll")))));
        document.Save(root);
        File.WriteAllText(Path.Combine(graph.DirectoryPath, "contribution.json"), "not a selected manifest");
        File.WriteAllText(Path.Combine(graph.DirectoryPath, "types.tgz"), "not a selected package");
        Root(root);
        await fixture.RestoreAsync(root);
        var result = await fixture.BuildAsync(root);
        result.Passed();
        AssertClosure(result, root, [root], ["Visible@v1"]);
        AssertNestedValue(result, root, "Visible@v1", "data", "value");
        Assert.Equal(0, result.Count("BicepTypeGenerationValidateChildResponse"));
    }

    [Fact]
    public async Task CollidingVariants_AreRejectedBeforeRootConsumption()
    {
        var graph = new ProjectGraphFixture(fixture);
        var root = graph.Create("Extension", resource: "RootResource");
        var shared = graph.Create("Shared");
        ConfigureVariants(shared);
        Reference(root, shared, ("AdditionalProperties", "SchemaFlavor=Public"));
        Reference(root, shared, ("AdditionalProperties", "SchemaFlavor=Internal"));
        Root(root);
        await fixture.RestoreAsync(root);
        var first = await fixture.BuildAsync(root, "Build", "-m:1");
        first.Passed();
        var package = Assert.Single(RootResult(first, root).Packages);
        var before = Snapshot(package);
        Settings(shared, ("IntermediateOutputPath", @"obj\shared\$(Configuration)\"), ("OutputPath", @"bin\shared\$(Configuration)\"));
        var failed = await fixture.BuildAsync(root, "Build", "-m:1");
        AssertFailed(failed, root, package, before, "TG3102");
        Assert.Contains("is shared by", failed.Log);
        var variants = Observe(failed, "Build", shared);
        Assert.Equal(2, variants.Length);
        Assert.All(variants, value => Assert.Contains(value.Variant, failed.Log));
        Assert.Contains("CarrierPath", failed.Log);
        Assert.Equal(0, failed.Count("BicepTypeGenerationGeneratePackage"));
    }

    [Fact]
    public async Task MissingProjectAndUnsupportedReplacementTarget_FailWithoutPartialResults()
    {
        var (root, child) = TwoProjects();
        await fixture.RestoreAsync(root);
        var first = await fixture.BuildAsync(root);
        first.Passed();
        var package = Assert.Single(RootResult(first, root).Packages);
        var before = Snapshot(package);
        var document = XDocument.Load(root);
        document.Descendants("ProjectReference").Single().SetElementValue("Targets", "GetTargetPath");
        document.Save(root);
        var unsupported = await fixture.BuildAsync(root);
        AssertFailed(unsupported, root, package, before, "unsupported targets 'GetTargetPath'");
        document.Descendants("ProjectReference").Single().Element("Targets")!.Remove();
        document.Save(root);
        File.Move(child, child + ".saved");
        var missing = await fixture.BuildAsync(root);
        AssertFailed(missing, root, package, before, "normal prepared request");
    }

    [Fact]
    public async Task UnsupportedProducerAndOuterQuery_AreExplicitFailures()
    {
        var graph = new ProjectGraphFixture(fixture);
        var root = graph.Create("Extension", resource: "RootResource");
        var child = graph.Create("Child", "netstandard2.1");
        Reference(root, child); Root(root);
        await fixture.RestoreAsync(root);
        var unsupported = await fixture.BuildAsync(root);
        Assert.NotEqual(0, unsupported.ExitCode);
        Assert.Contains("netstandard2.0 inner build", unsupported.Log);
        Assert.Equal(0, unsupported.Count("BicepTypeGenerationGeneratePackage"));
        var outer = graph.Create("Outer", "net10.0;netstandard2.0");
        await fixture.RestoreAsync(outer);
        var query = await fixture.BuildAsync(outer, "GetBicepTypeGenerationContributionArtifacts");
        Assert.NotEqual(0, query.ExitCode);
        Assert.Contains("outer build has no contribution", query.Log);
        Assert.Equal(0, query.Count("Csc"));
    }

    [Fact]
    public async Task EmptyContributorWithAnotherPackageVersion_IsRejected()
    {
        var graph = new ProjectGraphFixture(fixture);
        var root = graph.Create("Extension", resource: "RootResource");
        var storage = graph.Create("Storage", resource: "Storage");
        var database = graph.Create("Database", resource: "Database");
        var child = graph.Create("Shared", authoring: false);
        Reference(root, storage); Reference(root, database); Reference(storage, child); Reference(database, child); Root(root);
        await fixture.RestoreAsync(root);
        var first = await fixture.BuildAsync(root);
        first.Passed();
        AssertClosure(first, root, [root, storage, database, child], ["RootResource@v1", "Storage@v1", "Database@v1"]);
        var package = Assert.Single(RootResult(first, root).Packages);
        var before = Snapshot(package);
        var version = await fixture.UpgradeVersionAsync();
        var document = XDocument.Load(child);
        document.Descendants("PackageReference").Single(item => (string?)item.Attribute("Include") == "Bicep.TypeGeneration.Build").SetAttributeValue("Version", version);
        document.Save(child);
        await fixture.RestoreAsync(root);
        var failed = await fixture.BuildAsync(root);
        AssertFailed(failed, root, package, before, "TG3001");
        Assert.Contains(version, failed.Log);
        Assert.Contains(fixture.Version, failed.Log);
        Assert.Equal(0, failed.Count("BicepTypeGenerationGeneratePackage"));
    }

    [Fact]
    public async Task Collection_DoesNotDependOnTheTestObserver()
    {
        var (root, child) = TwoProjects();
        foreach (var project in new[] { root, child }) { File.WriteAllText(Path.Combine(Path.GetDirectoryName(project)!, "Hooks.targets"), "<Project />"); }
        var result = await fixture.DotnetBuildAsync(root);
        result.Passed();
        Assert.Empty(Observe(result, "Build"));
        Assert.Equal(2, result.Count("Csc"));
        Assert.Equal(2, result.Count("BicepTypeGenerationCombineArtifacts"));
        var package = ProductionPackageFixture.State(root, "net10.0", "types.tgz");
        Assert.Equal(["ChildResource@v1", "RootResource@v1"], ReadArchive(package).Index.GetProperty("resources").EnumerateObject().Select(value => value.Name));
        var before = Snapshot(package);
        var repeated = await fixture.DotnetBuildAsync(root);
        repeated.Passed();
        Assert.Equal(0, repeated.Count("Csc"));
        Assert.Equal(2, repeated.Count("BicepTypeGenerationVerifyContribution"));
        Assert.Equal(before.Bytes, File.ReadAllBytes(package));
        Assert.Equal(before.Time, File.GetLastWriteTimeUtc(package));
    }

    [Theory]
    [InlineData("marker")]
    [InlineData("request")]
    public async Task LostReferenceState_CannotSilentlyShrinkTheSelectedClosure(string part)
    {
        var (root, _) = TwoProjects();
        await fixture.RestoreAsync(root);
        var first = await fixture.BuildAsync(root);
        first.Passed();
        var package = Assert.Single(RootResult(first, root).Packages);
        var before = Snapshot(package);
        if (part == "marker")
        {
            Hook(root, "DropMarkerForTest", "BeforeTargets", "CaptureBicepTypeGenerationReferenceRequests",
                new XElement("ItemGroup", new XElement("_MSBuildProjectReferenceExistent", new XElement("BicepTypeGenerationDirectReferenceId", ""))));
        }
        else
        {
            Hook(root, "DropRequestForTest", "AfterTargets", "CaptureBicepTypeGenerationReferenceRequests",
                new XElement("ItemGroup", new XElement("_BicepTypeGenerationReferenceRequests", new XAttribute("Remove", "@(_BicepTypeGenerationReferenceRequests)"))));
        }
        var failed = await fixture.BuildAsync(root);
        AssertFailed(failed, root, package, before, part == "marker" ? "normal prepared request" : "missing or unexpected");
        Assert.Equal(0, failed.Count("BicepTypeGenerationGeneratePackage"));
    }

    [Fact]
    public async Task ReturnedCarrierPaths_PreserveSemicolonsUnicodeAndLiteralEscapes()
    {
        var (root, child) = TwoProjects();
        var suffix = "generated ; \u8def\u5f84 %3B";
        Settings(child, ("CompilerGeneratedFilesOutputPath", @"obj\Release\net10.0\generated %3B " + "\u8def\u5f84" + " %253B"));
        await fixture.RestoreAsync(root);
        var result = await fixture.BuildAsync(root);
        result.Passed();
        AssertClosure(result, root, [root, child], ["RootResource@v1", "ChildResource@v1"]);
        var original = Assert.Single(Observe(result, "Build", child)).Items[0];
        var returned = Assert.Single(RootResult(result, root).Items, item => item.Metadata["ProjectPath"] == child);
        Assert.Contains(suffix, original.ItemSpec);
        Assert.Equal(original.ItemSpec, returned.ItemSpec);
        foreach (var field in DescriptorFields) { Assert.Equal(original.Metadata[field], returned.Metadata[field]); }
        Assert.True(File.Exists(returned.ItemSpec));
    }

    private (string Root, string Child) TwoProjects()
    {
        var graph = new ProjectGraphFixture(fixture);
        var root = graph.Create("Extension", resource: "RootResource");
        var child = graph.Create("Child", resource: "ChildResource");
        Reference(root, child); Root(root);
        return (root, child);
    }

    private static void AssertNestedValue(PackageBuildResult result, string root, string identity, string nestedProperty, string leafProperty)
    {
        var (index, types) = ReadArchive(Assert.Single(RootResult(result, root).Packages));
        var definition = Resolve(index.GetProperty("resources").GetProperty(identity), types, crossFile: true);
        var body = Resolve(definition.GetProperty("body"), types);
        var union = Resolve(body.GetProperty("properties").GetProperty(nestedProperty).GetProperty("type"), types);
        var nested = Assert.Single(union.GetProperty("elements").EnumerateArray().Select(value => Resolve(value, types)),
            value => value.GetProperty("$type").GetString() == "ObjectType");
        Assert.True(nested.GetProperty("properties").TryGetProperty(leafProperty, out _));
    }

    private static (byte[] Bytes, DateTime Time) Snapshot(string path) => (File.ReadAllBytes(path), File.GetLastWriteTimeUtc(path));

    private static void AssertFailed(PackageBuildResult result, string root, string package, (byte[] Bytes, DateTime Time) before, string code)
    {
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(code, result.Log);
        Assert.Empty(Observe(result, "Root", root));
        Assert.Equal(before.Bytes, File.ReadAllBytes(package));
        Assert.Equal(before.Time, File.GetLastWriteTimeUtc(package));
    }

    private static void AssertClosure(PackageBuildResult result, string root, string[] projects, string[] resources)
    {
        var output = RootResult(result, root);
        Assert.Equal(projects.Order(StringComparer.Ordinal), output.Items.Select(item => item.Metadata["ProjectPath"]).Order(StringComparer.Ordinal));
        Assert.Equal(root, output.Items[0].Metadata["ProjectPath"]);
        var package = Assert.Single(output.Packages);
        var (index, _) = ReadArchive(package);
        Assert.Equal(resources.Order(StringComparer.Ordinal), index.GetProperty("resources").EnumerateObject().Select(value => value.Name).Order(StringComparer.Ordinal));
        foreach (var item in output.Items)
        {
            Assert.Equal(item.ItemSpec, item.Metadata["CarrierPath"]);
            foreach (var field in new[] { "CarrierPath", "ImplementationAssemblyPath", "ProducerContextPath" }) { Assert.True(File.Exists(item.Metadata[field])); }
            Assert.False(File.Exists(item.Metadata["PendingMarkerPath"]));
            if (item.Metadata["ProjectPath"] != root)
            {
                foreach (var field in new[] { "CarrierPath", "ImplementationAssemblyPath", "ProducerContextPath", "PendingMarkerPath" })
                { Assert.DoesNotContain(item.Metadata[field], output.FileWrites); }
            }
        }
        Assert.DoesNotContain(package, output.FileWrites);
        AssertSameRequests(result);
    }

    private static void AssertSameRequests(PackageBuildResult result)
    {
        var builds = Observe(result, "Build");
        foreach (var query in Observe(result, "Query"))
        {
            var normal = Assert.Single(builds, value => value.Project == query.Project && value.Variant == query.Variant);
            Assert.Equal(normal.Globals.OrderBy(pair => pair.Key), query.Globals.OrderBy(pair => pair.Key));
            Assert.Equal(query.Variant, Assert.Single(query.Items).Metadata["BuildVariantKey"]);
        }
    }

    private static readonly string[] DescriptorFields =
    [
        "ProjectPath", "TargetFramework", "Configuration", "Platform", "RuntimeIdentifier", "BuildVariantKey", "ProtocolVersion", "ProducerVersion",
        "AssemblyName", "AssemblyIdentity", "CarrierPath", "ImplementationAssemblyPath", "ProducerContextPath", "PendingMarkerPath", "ManifestContentHash", "AssemblyMvid",
    ];
}
