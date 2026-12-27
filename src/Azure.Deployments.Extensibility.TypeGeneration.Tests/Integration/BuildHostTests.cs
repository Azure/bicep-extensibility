// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.IO.Compression;
using System.Xml.Linq;
using Azure.Deployments.Extensibility.TypeGeneration.Tests.Support;
using Xunit;
using static Azure.Deployments.Extensibility.TypeGeneration.Tests.Support.ProjectGraphFixture;
using static Azure.Deployments.Extensibility.TypeGeneration.Tests.Support.ProductionPackageFixture;
using static Azure.Deployments.Extensibility.TypeGeneration.Tests.Support.TypePackageTestReader;

namespace Azure.Deployments.Extensibility.TypeGeneration.Tests.Integration;

[Trait("Category", "Integration")]
public class BuildHostTests(ProductionPackageFixture fixture) : IClassFixture<ProductionPackageFixture>
{
    public static IEnumerable<object[]> GlobalPolicies()
    {
        foreach (var multi in new[] { false, true })
        {
            foreach (var (name, value) in new[]
            {
                ("BicepTypeGenerationEnabled", "true"), ("BicepTypeGenerationIncludeProjectReferences", "false"),
                ("BicepTypeGenerationTargetFramework", "net10.0"), ("BicepTypeGenerationOutputPath", "types.tgz"),
                ("BicepExtensionName", "Contoso"), ("BicepExtensionVersion", "1.2"), ("BicepExtensionIsSingleton", "false"),
            }) { yield return [multi, name, value]; }
        }
    }

    [Theory]
    [MemberData(nameof(GlobalPolicies))]
    public async Task RootPolicies_AreRejectedAsGlobalsInInnerAndOuterBuilds(bool multi, string name, string value)
    {
        var root = CreateRoot(multi);
        await fixture.RestoreAsync(root);
        var failed = await fixture.BuildAsync(root, "Build", "-p:" + name + "=" + value);
        Assert.NotEqual(0, failed.ExitCode);
        Assert.Contains(name + "' must not be supplied as a global property", failed.Log);
        AssertNoGeneration(failed);
    }

    [Theory]
    [InlineData("")]
    [InlineData("FALSE")]
    [InlineData("TrUe")]
    public async Task ValidBooleanForms_PreserveDefaultsAndCaseInsensitivePolicy(string value)
    {
        var root = CreateRoot();
        Settings(root, ("BicepTypeGenerationIncludeProjectReferences", value), ("BicepExtensionIsSingleton", value));
        await fixture.RestoreAsync(root);
        var result = await fixture.BuildAsync(root);
        result.Passed();
        Assert.Equal(value == "TrUe", ReadArchive(RootResult(result, root).Packages[0]).Index.GetProperty("settings").GetProperty("isSingleton").GetBoolean());
        Assert.Equal(value == "TrUe" ? 1 : 0, result.Count("BicepTypeGenerationCombineArtifacts"));
        Settings(root, ("BicepTypeGenerationEnabled", value));
        var selected = await fixture.BuildAsync(root);
        selected.Passed();
        Assert.Equal(value == "TrUe" ? 1 : 0, Observe(selected, "Root", root).Length);
    }

    [Theory]
    [InlineData("BicepTypeGenerationEnabled")]
    [InlineData("BicepTypeGenerationIncludeProjectReferences")]
    [InlineData("BicepExtensionIsSingleton")]
    public async Task InvalidBooleanPolicy_IsNotSilentlyTreatedAsFalse(string property)
    {
        var root = CreateRoot();
        Settings(root, (property, "flase"));
        await fixture.RestoreAsync(root);
        var failed = await fixture.BuildAsync(root);
        Assert.NotEqual(0, failed.ExitCode);
        Assert.Contains(property + " must be true or false", failed.Log);
        Assert.Empty(Observe(failed, "Root", root));
    }

    [Theory]
    [InlineData("8.0.428")]
    [InlineData("10.0.404-preview.1")]
    public async Task UnsupportedVersionGuard_RunsBeforeManagedTaskLoading(string version)
    {
        var root = CreateRoot();
        await fixture.RestoreAsync(root);
        var failed = await fixture.BuildAsync(root, "Build", "-p:NETCoreSdkVersion=" + version);
        Assert.NotEqual(0, failed.ExitCode);
        Assert.Contains("requires a supported released .NET 10 SDK", failed.Log);
        AssertNoGeneration(failed);
        Assert.DoesNotContain(failed.Tasks.Keys, task => task.StartsWith("BicepTypeGeneration", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Core", "18.9.15", "10.0.404", true, "CurrentRuntime", "false")]
    [InlineData("Full", "18.0", "10.0.404", true, "NET", "true")]
    [InlineData("Full", "18.11.1", "10.0.404", true, "NET", "true")]
    [InlineData("Full", "17.14", "10.0.404", false, "", "")]
    [InlineData("Mono", "18.0", "10.0.404", false, "", "")]
    [InlineData("Full", "18.0", "10.0.404-preview.1", false, "", "")]
    [InlineData("Full", "18.0", "8.0.428", false, "", "")]
    public async Task HostGuardBoundary_SelectsCoreOrVS2026TaskRuntime(
        string runtime, string version, string sdk, bool supported, string taskRuntime, string ide)
    {
        var directory = Path.Combine(fixture.Root, "host-gate-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        using var package = ZipFile.OpenRead(Path.Combine(fixture.Feed, $"Bicep.TypeGeneration.Build.{fixture.Version}.nupkg"));
        using var reader = new StreamReader(package.GetEntry("integration/Bicep.TypeGeneration.Tasks.targets")!.Open());
        var gate = Path.Combine(directory, "Gate.targets");
        File.WriteAllText(gate, (await reader.ReadToEndAsync())
            .Replace("$(MSBuildRuntimeType)", "$(ProbeRuntime)", StringComparison.Ordinal)
            .Replace("$(MSBuildVersion)", "$(ProbeVersion)", StringComparison.Ordinal));
        var project = Path.Combine(directory, "Gate.csproj");
        new XDocument(new XElement("Project",
            new XElement("PropertyGroup",
                new XElement("ProbeRuntime", runtime), new XElement("ProbeVersion", version),
                new XElement("NETCoreSdkVersion", sdk), new XElement("UsingMicrosoftNETSdk", "true")),
            new XElement("Import", new XAttribute("Project", gate)),
            new XElement("Target", new XAttribute("Name", "Probe"), new XAttribute("DependsOnTargets", "ValidateBicepTypeGenerationHost"),
                new XElement("Message", new XAttribute("Importance", "high"),
                    new XAttribute("Text", "HOST_GATE|$(_BicepTypeGenerationTaskRuntime)|$(_BicepTypeGenerationSupportsVisualStudioBuild)")))))
            .Save(project);
        var result = await fixture.BuildAsync(project, "Probe");
        AssertNoGeneration(result);
        Assert.DoesNotContain(result.Tasks.Keys, task => task.StartsWith("BicepTypeGeneration", StringComparison.Ordinal));
        if (supported)
        {
            result.Passed();
            Assert.Contains($"HOST_GATE|{taskRuntime}|{ide}", result.Log);
        }
        else
        {
            Assert.NotEqual(0, result.ExitCode);
            Assert.Contains("TG3101", result.Log);
            Assert.DoesNotContain("HOST_GATE|", result.Log);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvalidSelectorsAndUnsupportedOuterFrameworks_FailBeforeDispatch(bool unsupportedInner)
    {
        var root = CreateRoot(multi: true);
        if (unsupportedInner)
        {
            var document = XDocument.Load(root);
            document.Descendants("TargetFrameworks").Single().Value = "net10.0;netstandard2.1";
            document.Save(root);
        }
        else { Settings(root, ("BicepTypeGenerationTargetFramework", "net9.0")); }
        await fixture.RestoreAsync(root);
        var failed = await fixture.BuildAsync(root);
        Assert.NotEqual(0, failed.ExitCode);
        Assert.Contains(unsupportedInner ? "selected net10.0 or netstandard2.0 inner build" : "declared supported framework", failed.Log);
        AssertNoGeneration(failed);
    }

    [Theory]
    [InlineData("Build")]
    [InlineData("Clean")]
    [InlineData("Rebuild")]
    [InlineData("single-framework")]
    public async Task MultiTargetExternalOutputWithoutSelector_IsRejectedWithoutTouchingFiles(string target)
    {
        var root = CreateRoot(multi: true);
        var sentinel = Path.Combine(fixture.Root, Guid.NewGuid().ToString("N") + ".tgz");
        File.WriteAllText(sentinel, "author-owned");
        var before = Snapshot([sentinel, Path.Combine(Path.GetDirectoryName(root)!, "Model.cs")]);
        Settings(root, ("BicepTypeGenerationOutputPath", sentinel));
        await fixture.RestoreAsync(root);
        var failed = target == "single-framework" ? await fixture.DotnetBuildAsync(root, "--no-restore", "-f", "net10.0") :
            await fixture.BuildAsync(root, target);
        Assert.NotEqual(0, failed.ExitCode);
        Assert.Contains("multi-target root without a selector", failed.Log);
        AssertNoGeneration(failed);
        Assert.Equal(0, failed.Count("BicepTypeGenerationCleanArtifacts"));
        AssertUnchanged(before);
    }

    [Theory]
    [InlineData("source")]
    [InlineData("project")]
    [InlineData("assembly")]
    [InlineData("stamp")]
    [InlineData("receipt")]
    public async Task ProtectedLocalDestinations_BlockPublicationAndClean(string destinationKind)
    {
        var root = CreateRoot();
        await fixture.RestoreAsync(root);
        var first = await fixture.BuildAsync(root);
        first.Passed();
        var output = RootResult(first, root);
        var descriptor = output.Items[0];
        var path = destinationKind switch
        {
            "source" => Path.Combine(Path.GetDirectoryName(root)!, "Model.cs"),
            "project" => root,
            "assembly" => descriptor.Metadata["ImplementationAssemblyPath"],
            "stamp" => descriptor.Metadata["ProducerContextPath"],
            _ => State(root, "net10.0", "package-ownership.json"),
        };
        if (destinationKind == "receipt") { File.WriteAllText(path, "reserved receipt"); }
        Settings(root, ("BicepTypeGenerationOutputPath", path));
        var before = Snapshot([path, output.Packages[0]]);
        foreach (var target in new[] { "Build", "Clean" })
        {
            var failed = await fixture.BuildAsync(root, target);
            Assert.NotEqual(0, failed.ExitCode);
            Assert.Contains("TG3101", failed.Log);
            Assert.Empty(Observe(failed, "Root", root));
            AssertUnchanged(before);
        }
    }

    [Theory]
    [InlineData("PrepareBicepTypeGenerationCompilerContext", "The evaluated producer layout changed")]
    [InlineData("VerifyBicepTypeGenerationContribution", "output plan changed after local production")]
    [InlineData("CompleteBicepTypeGenerationProjectBuild", "root output plan changed")]
    public async Task LatePlanChanges_CannotAuthorizeDifferentOutputs(string after, string message)
    {
        var root = CreateRoot();
        await fixture.RestoreAsync(root);
        var first = await fixture.BuildAsync(root);
        first.Passed();
        var before = Snapshot(RootResult(first, root).Packages);
        var field = after.StartsWith("Prepare", StringComparison.Ordinal) ? "IntermediateOutputPath" : "BicepTypeGenerationOutputPath";
        var value = field == "IntermediateOutputPath" ? "obj\\changed\\" : Path.Combine(fixture.Root, Guid.NewGuid().ToString("N") + ".tgz");
        Hook(root, "ChangePlanForTest", "AfterTargets", after, new XElement("PropertyGroup", new XElement(field, value)));
        var failed = await fixture.BuildAsync(root);
        Assert.NotEqual(0, failed.ExitCode);
        Assert.Contains(message, failed.Log, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(Observe(failed, "Root", root));
        AssertUnchanged(before);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GraphDiagnosticRequests_DoNotChangeFormalArtifacts(bool badSource)
    {
        var graph = new ProjectGraphFixture(fixture);
        var root = graph.Create("Extension", resource: "Root");
        var child = graph.Create("Child", "netstandard2.0", resource: "Child");
        Reference(root, child); Root(root);
        await fixture.RestoreAsync(root);
        var first = await fixture.BuildAsync(root);
        first.Passed();
        var paths = RootResult(first, root).Items.SelectMany(item => new[]
            { item.ItemSpec, item.Metadata["ImplementationAssemblyPath"], item.Metadata["ProducerContextPath"] })
            .Concat(RootResult(first, root).Packages).ToArray();
        var before = Snapshot(paths);
        if (badSource) { Source(root, Resource("Extension", "Root", "double")); }
        var diagnostic = await fixture.BuildAsync(root, "Compile", "-p:DesignTimeBuild=true", "-p:BuildingProject=false", "-p:SkipCompilerExecution=true");
        diagnostic.Passed();
        Assert.Equal(0, diagnostic.Count("BicepTypeGenerationVerifyContribution"));
        Assert.Equal(0, diagnostic.Count("BicepTypeGenerationGeneratePackage"));
        Assert.Equal(0, diagnostic.Count("BicepTypeGenerationPrepareCompilation"));
        Assert.Equal(0, diagnostic.Count("BicepTypeGenerationCombineArtifacts"));
        AssertUnchanged(before);
    }

    [Fact]
    public async Task NoDebugInformation_StillProducesAValidPackage()
    {
        var root = CreateRoot();
        Settings(root, ("DebugType", "none"), ("DebugSymbols", "false"));
        await fixture.RestoreAsync(root);
        var result = await fixture.BuildAsync(root);
        result.Passed();
        _ = ReadArchive(RootResult(result, root).Packages[0]);
        Assert.False(File.Exists(Path.Combine(Intermediate(root, "net10.0"), "Extension.pdb")));
    }

    [Fact]
    public async Task MissingRequiredBuildAsset_FailsAtImportInsteadOfReturningEmptySuccess()
    {
        var root = CreateRoot();
        await fixture.RestoreAsync(root);
        var asset = Path.Combine(fixture.Cache, "bicep.typegeneration.build", fixture.Version, "integration", "Bicep.TypeGeneration.Tasks.targets");
        var saved = asset + ".saved";
        File.Move(asset, saved);
        try
        {
            var failed = await fixture.BuildAsync(root);
            Assert.NotEqual(0, failed.ExitCode);
            Assert.Contains("MSB4019", failed.Log);
            Assert.Contains("Bicep.TypeGeneration.Tasks.targets", failed.Log);
            AssertNoGeneration(failed);
        }
        finally { File.Move(saved, asset); }
    }

    [Fact]
    public async Task PlanningRequiresTheDirectPackageReference()
    {
        var root = CreateRoot();
        await fixture.RestoreAsync(root);
        Hook(root, "RemovePackageItemForTest", "BeforeTargets", "GetBicepTypeGenerationOutputPlan",
            new XElement("ItemGroup", new XElement("PackageReference", new XAttribute("Remove", "Bicep.TypeGeneration.Build"))));
        var failed = await fixture.BuildAsync(root);
        Assert.NotEqual(0, failed.ExitCode);
        Assert.Contains("direct PackageReference", failed.Log);
        AssertNoGeneration(failed);
    }

    [Fact]
    public async Task StaticGraphMode_IsRejectedBeforeTypeGenerationTasks()
    {
        var root = CreateRoot();
        await fixture.RestoreAsync(root);
        var failed = await fixture.BuildAsync(root, "Build", "-graphBuild");
        Assert.NotEqual(0, failed.ExitCode);
        Assert.Contains("Static graph builds are unsupported", failed.Log);
        AssertNoGeneration(failed);
    }

    private string CreateRoot(bool multi = false)
    {
        var graph = new ProjectGraphFixture(fixture);
        var root = graph.Create("Extension", multi ? "net10.0;netstandard2.0" : "net10.0", resource: "Resource");
        Root(root, recursive: false);
        return root;
    }

    [Fact]
    public async Task ActualVisualBasicProject_IsRejectedBeforeManagedTypeGenerationTasks()
    {
        var root = CreateRoot();
        var project = Path.ChangeExtension(root, ".vbproj");
        File.Move(root, project);
        await fixture.RestoreAsync(project);
        var failed = await fixture.BuildAsync(project);
        Assert.NotEqual(0, failed.ExitCode);
        Assert.Contains("ordinary SDK-style C# build", failed.Log);
        AssertNoGeneration(failed);
        Assert.Equal(0, failed.Count("Vbc"));
        Assert.DoesNotContain(failed.Tasks.Keys, task => task.StartsWith("BicepTypeGeneration", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("missing", "exactly one output plan")]
    [InlineData("duplicate", "Missing, duplicate, or unexpected")]
    [InlineData("project", "Missing, duplicate, or unexpected")]
    [InlineData("framework", "netstandard2.0")]
    [InlineData("dispatch", "Missing, duplicate, or unexpected")]
    [InlineData("cancel", "cancelled")]
    public async Task MalformedOuterPlans_FailWithTheRealEngineBeforeCompilerWork(string fault, string message)
    {
        var root = CreateRoot(multi: true);
        Settings(root, ("InnerTargets", "Build"));
        var hooksPath = Path.Combine(Path.GetDirectoryName(root)!, "Hooks.targets");
        var hooks = XDocument.Load(hooksPath);
        hooks.Root!.Add(new XElement("UsingTask", new XAttribute("TaskName", "OuterPlanFaultTask"), new XAttribute("AssemblyFile", fixture.Inspector)));
        hooks.Save(hooksPath);
        Hook(root, "CheckMalformedPlan", "DependsOnTargets", "ValidateBicepTypeGenerationOuterBuildPlans",
            new XElement("OuterPlanFaultTask", new XAttribute("ProjectPath", "$(MSBuildProjectFullPath)"), new XAttribute("Fault", fault),
                new XAttribute("Plans", "@(_BicepTypeGenerationInnerOutputPlans)"), new XAttribute("Dispatch", "@(_InnerBuildProjects)")));
        await fixture.RestoreAsync(root);
        var failed = await fixture.BuildAsync(root, "CheckMalformedPlan");
        Assert.NotEqual(0, failed.ExitCode);
        Assert.Contains(message, failed.Log, StringComparison.OrdinalIgnoreCase);
        AssertNoGeneration(failed);
        Assert.False(File.Exists(Carrier(root, "net10.0")));
        Assert.False(File.Exists(Carrier(root, "netstandard2.0")));
    }

    [Fact]
    public async Task IsolatedRecursiveBuild_CannotUseUncachedChildQueriesAsNormalBuildEvidence()
    {
        var graph = new ProjectGraphFixture(fixture);
        var root = graph.Create("Extension", resource: "Root");
        var child = graph.Create("Child", resource: "Child");
        Reference(root, child); Root(root);
        await fixture.RestoreAsync(root);
        var failed = await fixture.BuildAsync(root, "Build", "-isolateProjects");
        Assert.NotEqual(0, failed.ExitCode);
        Assert.Contains("MSB425", failed.Log);
        Assert.Empty(Observe(failed, "Root", root));
    }

    [Fact]
    public async Task RelativeOutputWithLiteralCharacters_RoundTripsThroughBuildAndClean()
    {
        var root = CreateRoot();
        Settings(root, ("BicepTypeGenerationOutputPath", @"artifacts\types %3B " + "\u8def\u5f84" + " %253B.tgz"));
        await fixture.RestoreAsync(root);
        var first = await fixture.BuildAsync(root);
        first.Passed();
        var expected = Path.Combine(Path.GetDirectoryName(root)!, "artifacts", "types ; \u8def\u5f84 %3B.tgz");
        Assert.Equal(expected, Assert.Single(RootResult(first, root).Packages));
        var before = Snapshot([expected, State(root, "net10.0", "package-ownership.json")]);
        (await fixture.BuildAsync(root)).Passed();
        AssertUnchanged(before);
        var clean = await fixture.BuildAsync(root, "Clean");
        clean.Passed();
        AssertNoGeneration(clean);
        Assert.False(File.Exists(expected));
        Assert.False(File.Exists(State(root, "net10.0", "package-ownership.json")));
    }

    private static void AssertNoGeneration(PackageBuildResult result)
    {
        Assert.Equal(0, result.Count("Csc"));
        Assert.Equal(0, result.Count("BicepTypeGenerationVerifyContribution"));
        Assert.Equal(0, result.Count("BicepTypeGenerationGeneratePackage"));
    }

    private static Dictionary<string, (byte[] Bytes, DateTime Time)> Snapshot(string[] paths) =>
        paths.ToDictionary(path => path, path => (File.ReadAllBytes(path), File.GetLastWriteTimeUtc(path)));

    private static void AssertUnchanged(Dictionary<string, (byte[] Bytes, DateTime Time)> snapshot)
    {
        foreach (var (path, expected) in snapshot)
        {
            Assert.Equal(expected.Bytes, File.ReadAllBytes(path));
            Assert.Equal(expected.Time, File.GetLastWriteTimeUtc(path));
        }
    }
}
