// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Azure.Deployments.Extensibility.TypeGeneration.Tests.Support;
using Xunit;
using static Azure.Deployments.Extensibility.TypeGeneration.Tests.Support.ProjectGraphFixture;
using static Azure.Deployments.Extensibility.TypeGeneration.Tests.Support.ProductionPackageFixture;
using static Azure.Deployments.Extensibility.TypeGeneration.Tests.Support.TypePackageTestReader;

namespace Azure.Deployments.Extensibility.TypeGeneration.Tests.Integration;

[Trait("Category", "Integration")]
public class BuildLifecycleTests(ProductionPackageFixture fixture) : IClassFixture<ProductionPackageFixture>
{
    [Theory]
    [InlineData("default")]
    [InlineData("intermediate")]
    [InlineData("external")]
    [InlineData("in-project")]
    public async Task OwnedOutputs_AreReusedCleanedAndRebuiltWithoutTrackerOwnership(string location)
    {
        var project = CreateRoot();
        var destination = Destination(project, location);
        Settings(project, ("BicepTypeGenerationOutputPath", destination));
        await fixture.RestoreAsync(project);
        var first = await fixture.BuildAsync(project);
        first.Passed();
        Assert.Equal(destination, Assert.Single(RootResult(first, project).Packages));
        var receipt = State(project, "net10.0", "package-ownership.json");
        var owned = location == "default" ? new[] { destination } : [destination, receipt];
        if (location != "default") { AssertReceipt(project, "net10.0", destination); }
        var before = Snapshot(owned);
        var repeated = await fixture.BuildAsync(project);
        repeated.Passed();
        Assert.Equal(0, repeated.Count("Csc"));
        AssertUnchanged(before);
        AssertNotTracked(repeated, project, "net10.0", destination);
        Source(project, Resource("Extension", "Resource", "bool"));
        var changed = await fixture.BuildAsync(project);
        changed.Passed();
        Assert.False(before[destination].Bytes.AsSpan().SequenceEqual(File.ReadAllBytes(destination)));
        if (location != "default") { AssertReceipt(project, "net10.0", destination); }
        before = Snapshot(owned);
        AssertNotTracked(changed, project, "net10.0", destination);
        var stateKeep = State(project, "net10.0", "keep.txt");
        var otherGenerator = Path.Combine(Intermediate(project, "net10.0"), "generated", "OtherGenerator", "Keep.g.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(otherGenerator)!);
        File.WriteAllText(otherGenerator, "// another generator");
        File.WriteAllText(stateKeep, "unrelated");
        File.WriteAllText(State(project, "net10.0", "compilation.pending"), "interrupted");
        var stampTemporary = State(project, "net10.0", "producer-context." + Guid.NewGuid().ToString("N") + ".tmp");
        File.WriteAllText(stampTemporary, "abandoned producer stamp");
        var archiveTemporary = Path.Combine(Path.GetDirectoryName(destination)!, ".types.tgz." + Guid.NewGuid().ToString("N") + ".tmp");
        File.WriteAllText(archiveTemporary, "not cleanup authority");
        var clean = await fixture.DotnetCleanAsync(project, "-p:CleanupTag=different-global-context");
        clean.Passed();
        AssertCleanupOnly(clean);
        Assert.All(owned, path => Assert.False(File.Exists(path)));
        Assert.False(File.Exists(Carrier(project, "net10.0")));
        Assert.False(File.Exists(State(project, "net10.0", "producer-context.json")));
        Assert.False(File.Exists(State(project, "net10.0", "compilation.pending")));
        Assert.False(File.Exists(stampTemporary));
        Assert.True(File.Exists(stateKeep));
        Assert.True(File.Exists(otherGenerator));
        Assert.True(File.Exists(archiveTemporary));
        var query = await fixture.BuildAsync(project, "GetBicepTypeGenerationLocalContributionArtifact");
        Assert.NotEqual(0, query.ExitCode);
        Assert.Contains("No current normal Build completion", query.Log);
        File.WriteAllText(State(project, "net10.0", "compilation.pending"), "interrupted before Rebuild");
        var rebuilt = await fixture.DotnetBuildAsync(project, "--no-restore", "-t:Rebuild");
        rebuilt.Passed();
        Assert.Equal(1, rebuilt.Count("Csc"));
        Assert.Equal(1, rebuilt.Count("BicepTypeGenerationCleanArtifacts"));
        Assert.Equal(1, rebuilt.Count("BicepTypeGenerationVerifyContribution"));
        Assert.Equal(before[destination].Bytes, File.ReadAllBytes(destination));
        if (location != "default") { AssertReceipt(project, "net10.0", destination); }
        AssertNotTracked(rebuilt, project, "net10.0", destination);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(4, true)]
    public async Task MultiTargetRoot_UsesActualIsolatedPlansAndStandardCleanRebuild(int workers, bool customOutput)
    {
        var (root, shared) = CreateMultiTargetRoot();
        if (customOutput) { Settings(root, ("BicepTypeGenerationOutputPath", @"obj\$(Configuration)\$(TargetFramework)\custom.tgz")); }
        Hook(root, "ObserveOuterPlans", "AfterTargets", "ValidateBicepTypeGenerationOuterBuildPlans",
            new XElement("GraphObserver", new XAttribute("Stage", "Plans"), new XAttribute("ProjectPath", "$(MSBuildProjectFullPath)"),
                new XAttribute("Items", "@(_BicepTypeGenerationInnerOutputPlans)")));
        await fixture.RestoreAsync(root);
        var first = await fixture.BuildAsync(root, "Build", "-m:" + workers);
        first.Passed();
        Assert.Equal(3, first.Count("Csc"));
        var outputs = Observe(first, "Root", root);
        Assert.Equal(2, outputs.Length);
        var plans = Assert.Single(Observe(first, "Plans", root)).Items;
        Assert.Equal(2, plans.Length);
        foreach (var output in outputs)
        {
            var package = Assert.Single(output.Packages);
            Assert.StartsWith(Intermediate(root, output.Framework), package, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(new[] { output.Framework == "net10.0" ? "RootModern@v1" : "RootPortable@v1", "Shared@v1" },
                ReadArchive(package).Index.GetProperty("resources").EnumerateObject().Select(value => value.Name));
            var plan = Assert.Single(plans, item => item.Metadata["TargetFramework"] == output.Framework);
            Assert.Equal(root, plan.ItemSpec);
            Assert.Equal(output.Variant, plan.Metadata["BuildVariantKey"]);
            Assert.Equal(package, plan.Metadata["PackagePath"]);
            Assert.Equal(2, output.Items.Length);
            Assert.Contains(output.Items, item => item.Metadata["ProjectPath"] == shared && item.Metadata["TargetFramework"] == "netstandard2.0");
            if (customOutput) { AssertReceipt(root, output.Framework, package); }
            AssertNotTracked(first, root, output.Framework, package);
        }
        Assert.DoesNotContain(outputs, output => output.Framework.Length == 0);
        var files = outputs.SelectMany(output => customOutput
            ? new[] { output.Packages[0], State(root, output.Framework, "package-ownership.json") } : output.Packages).ToArray();
        var before = Snapshot(files);
        var repeated = await fixture.BuildAsync(root, "Build", "-m:" + workers);
        repeated.Passed();
        Assert.Equal(0, repeated.Count("Csc"));
        Assert.Equal(3, repeated.Count("BicepTypeGenerationVerifyContribution"));
        AssertUnchanged(before);
        var clean = await fixture.BuildAsync(root, "Clean", "-m:" + workers);
        clean.Passed();
        AssertCleanupOnly(clean);
        Assert.True(clean.Targets.ContainsKey("ValidateBicepTypeGenerationOuterCleanPlans"));
        Assert.False(clean.Targets.ContainsKey("ValidateBicepTypeGenerationOuterBuildPlans"));
        Assert.All(files, path => Assert.False(File.Exists(path)));
        var rebuilt = await fixture.BuildAsync(root, "Rebuild", "-m:" + workers);
        rebuilt.Passed();
        Assert.Equal(3, rebuilt.Count("Csc"));
        Assert.Equal(2, Observe(rebuilt, "Root", root).Length);
        Assert.True(rebuilt.Targets.ContainsKey("ValidateBicepTypeGenerationOuterCleanPlans"));
        Assert.True(rebuilt.Targets.ContainsKey("ValidateBicepTypeGenerationOuterBuildPlans"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Selector_ProducesOnlyTheChosenPackageAndLeavesUnselectedInnerBuildsLocal(bool unselectedOnly)
    {
        var (root, _) = CreateMultiTargetRoot();
        var destination = Path.Combine(fixture.Root, Guid.NewGuid().ToString("N"), "selected.tgz");
        Settings(root, ("BicepTypeGenerationTargetFramework", "net10.0"), ("BicepTypeGenerationOutputPath", destination));
        await fixture.RestoreAsync(root);
        var result = unselectedOnly
            ? await fixture.DotnetBuildAsync(root, "--no-restore", "-f", "netstandard2.0")
            : await fixture.BuildAsync(root);
        result.Passed();
        Assert.Equal(unselectedOnly ? 2 : 3, result.Count("Csc"));
        if (unselectedOnly)
        {
            Assert.Empty(Observe(result, "Root", root));
            Assert.False(File.Exists(destination));
            Assert.True(File.Exists(Carrier(root, "netstandard2.0")));
            Assert.Equal(0, result.Count("BicepTypeGenerationGeneratePackage"));
        }
        else
        {
            var output = Assert.Single(Observe(result, "Root", root));
            Assert.Equal("net10.0", output.Framework);
            Assert.Equal(destination, Assert.Single(output.Packages));
            Assert.True(File.Exists(Carrier(root, "netstandard2.0")));
            AssertReceipt(root, "net10.0", destination);
            var clean = await fixture.BuildAsync(root, "Clean");
            clean.Passed();
            AssertCleanupOnly(clean);
            Assert.False(File.Exists(destination));
        }
    }

    private string CreateRoot(string framework = "net10.0")
    {
        var graph = new ProjectGraphFixture(fixture);
        var root = graph.Create("Extension", framework, resource: "Resource");
        Root(root, recursive: false);
        return root;
    }

    [Fact]
    public async Task OneSuccessfulInnerPackage_IsNotRolledBackWhenAnotherInnerFails()
    {
        var (root, _) = CreateMultiTargetRoot();
        var model = Path.Combine(Path.GetDirectoryName(root)!, "Model.cs");
        File.AppendAllText(model, """

            #if NETSTANDARD2_0
            [BicepConfiguration] public class BadConfiguration
            { public System.Collections.Generic.Dictionary<int, string>? Broken { get; set; } }
            #endif
            """);
        await fixture.RestoreAsync(root);
        var failed = await fixture.BuildAsync(root, "Build", "-m:1");
        Assert.NotEqual(0, failed.ExitCode);
        Assert.Contains("TG1503", failed.Log);
        var committed = Assert.Single(Observe(failed, "Root", root));
        Assert.Equal("net10.0", committed.Framework);
        Assert.Equal(["RootModern@v1", "Shared@v1"], ReadArchive(committed.Packages[0]).Index.GetProperty("resources").EnumerateObject().Select(value => value.Name));
        Assert.False(File.Exists(State(root, "netstandard2.0", "types.tgz")));
    }

    [Fact]
    public async Task CleanupWarnings_FollowTheHostWarningAsErrorPolicyWithoutAdoptingHistory()
    {
        var project = CreateRoot();
        var package = Destination(project, "external");
        Settings(project, ("BicepTypeGenerationOutputPath", package));
        await fixture.RestoreAsync(project);
        (await fixture.BuildAsync(project)).Passed();
        File.Delete(package);
        var receipt = State(project, "net10.0", "package-ownership.json");
        File.WriteAllText(receipt, "unverified history");
        var before = Snapshot(receipt);
        var failed = await fixture.BuildAsync(project, "Clean", "-warnaserror:TG3202");
        Assert.NotEqual(0, failed.ExitCode);
        Assert.Contains("error TG3202", failed.Log);
        AssertCleanupOnly(failed);
        AssertUnchanged(before);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("version")]
    [InlineData("owner")]
    [InlineData("destination")]
    [InlineData("hash")]
    [InlineData("unknown")]
    [InlineData("duplicate")]
    [InlineData("malformed")]
    [InlineData("corrupt-archive")]
    [InlineData("valid-altered-archive")]
    public async Task UnprovenOwnership_BlocksBuildCleanAndRebuildBeforeDeletion(string fault)
    {
        var project = CreateRoot();
        var package = Destination(project, "external");
        Settings(project, ("BicepTypeGenerationOutputPath", package));
        await fixture.RestoreAsync(project);
        (await fixture.BuildAsync(project)).Passed();
        var receipt = State(project, "net10.0", "package-ownership.json");
        var data = JsonNode.Parse(File.ReadAllText(receipt))!.AsObject();
        var foreign = Path.Combine(fixture.Root, Guid.NewGuid().ToString("N") + ".tgz");
        File.WriteAllText(foreign, "do not follow a receipt");
        switch (fault)
        {
            case "missing": File.Delete(receipt); break;
            case "version": data["version"] = 2; break;
            case "owner": data["projectPath"] = Path.Combine(Path.GetDirectoryName(project)!, "Other.csproj"); break;
            case "destination": data["packagePath"] = foreign; break;
            case "hash": data["archiveSha256"] = new string('b', 64); break;
            case "unknown": data["extra"] = "not allowed"; break;
            case "duplicate": File.WriteAllText(receipt, "{\"version\":1," + File.ReadAllText(receipt)[1..]); break;
            case "malformed": File.WriteAllText(receipt, "not JSON"); break;
            case "corrupt-archive": File.WriteAllText(package, "not an archive"); break;
            case "valid-altered-archive":
                var bytes = File.ReadAllBytes(package);
                bytes[9] ^= 1;
                File.WriteAllBytes(package, bytes);
                _ = ReadArchive(package);
                break;
        }
        if (fault is "version" or "owner" or "destination" or "hash" or "unknown") { File.WriteAllText(receipt, data.ToJsonString()); }
        var defaultSlot = State(project, "net10.0", "types.tgz");
        File.WriteAllText(defaultSlot, "reserved default must survive failed preflight");
        var paths = new List<string> { package, foreign, defaultSlot, Carrier(project, "net10.0"), State(project, "net10.0", "producer-context.json") };
        if (File.Exists(receipt)) { paths.Add(receipt); }
        var before = Snapshot(paths.ToArray());
        foreach (var target in new[] { "Build", "Clean", "Rebuild" })
        {
            var failed = await fixture.BuildAsync(project, target);
            Assert.NotEqual(0, failed.ExitCode);
            Assert.Contains("TG3202", failed.Log);
            Assert.Empty(Observe(failed, "Root", project));
            AssertUnchanged(before);
            if (target != "Build") { AssertCleanupOnly(failed); }
            if (fault == "missing") { Assert.False(File.Exists(receipt)); }
        }
    }

    [Theory]
    [InlineData("matching")]
    [InlineData("historical")]
    [InlineData("malformed")]
    public async Task MissingArchive_CleansOnlyItsMatchingReceipt(string state)
    {
        var project = CreateRoot();
        var package = Destination(project, "external");
        Settings(project, ("BicepTypeGenerationOutputPath", package));
        await fixture.RestoreAsync(project);
        (await fixture.BuildAsync(project)).Passed();
        var receipt = State(project, "net10.0", "package-ownership.json");
        File.Delete(package);
        if (state == "historical") { Settings(project, ("BicepTypeGenerationOutputPath", Destination(project, "external"))); }
        if (state == "malformed") { File.WriteAllText(receipt, "unverified history"); }
        var before = Snapshot(receipt);
        var clean = await fixture.BuildAsync(project, "Clean");
        clean.Passed();
        AssertCleanupOnly(clean);
        if (state == "matching") { Assert.False(File.Exists(receipt)); }
        else { AssertUnchanged(before); }
        if (state == "malformed") { Assert.Contains("warning TG3202", clean.Log); }
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("default")]
    [InlineData("changed")]
    public async Task ChangedRootPolicy_NeverDeletesHistoricalNonDefaultOutputs(string policy)
    {
        var project = CreateRoot();
        var original = Destination(project, "external");
        Settings(project, ("BicepTypeGenerationOutputPath", original));
        await fixture.RestoreAsync(project);
        (await fixture.BuildAsync(project)).Passed();
        var receipt = State(project, "net10.0", "package-ownership.json");
        var old = Snapshot(original, receipt);
        var current = policy == "changed" ? Destination(project, "external") : State(project, "net10.0", "types.tgz");
        Settings(project, policy == "disabled" ? ("BicepTypeGenerationEnabled", "false") : ("BicepTypeGenerationOutputPath", policy == "default" ? "" : current));
        File.WriteAllText(State(project, "net10.0", "types.tgz"), "owned default");
        var clean = await fixture.BuildAsync(project, "Clean");
        clean.Passed();
        AssertCleanupOnly(clean);
        AssertUnchanged(old);
        Assert.False(File.Exists(State(project, "net10.0", "types.tgz")));
        if (policy == "disabled") { return; }
        var published = await fixture.BuildAsync(project);
        published.Passed();
        Assert.Equal(old[original].Bytes, File.ReadAllBytes(original));
        if (policy == "default") { AssertUnchanged(old); }
        else { AssertReceipt(project, "net10.0", current); }
        (await fixture.BuildAsync(project, "Clean")).Passed();
        Assert.False(File.Exists(current));
        Assert.Equal(old[original].Bytes, File.ReadAllBytes(original));
        Assert.Equal(policy == "default", File.Exists(receipt));
    }

    [Fact]
    public async Task ChangedSelector_PreservesTheUnselectedFrameworkReceiptAndArchive()
    {
        var (root, _) = CreateMultiTargetRoot();
        var original = Destination(root, "external");
        Settings(root, ("BicepTypeGenerationTargetFramework", "net10.0"), ("BicepTypeGenerationOutputPath", original));
        await fixture.RestoreAsync(root);
        (await fixture.BuildAsync(root)).Passed();
        var before = Snapshot(original, State(root, "net10.0", "package-ownership.json"));
        Settings(root, ("BicepTypeGenerationTargetFramework", "netstandard2.0"), ("BicepTypeGenerationOutputPath", Destination(root, "external")));
        var clean = await fixture.BuildAsync(root, "Clean");
        clean.Passed();
        AssertCleanupOnly(clean);
        AssertUnchanged(before);
    }

    [Fact]
    public async Task CleanupValidatesLocalReceiptTemporaries_AndNeverScansTheExternalDirectory()
    {
        var project = CreateRoot();
        var package = Destination(project, "external");
        Settings(project, ("BicepTypeGenerationOutputPath", package));
        await fixture.RestoreAsync(project);
        (await fixture.BuildAsync(project)).Passed();
        var receipt = State(project, "net10.0", "package-ownership.json");
        var owned = State(project, "net10.0", "package-ownership." + Guid.NewGuid().ToString("N") + ".tmp");
        var malformed = State(project, "net10.0", "package-ownership." + Guid.NewGuid().ToString("N") + ".tmp");
        var foreign = State(project, "net10.0", "package-ownership." + Guid.NewGuid().ToString("N") + ".tmp");
        var external = Path.Combine(Path.GetDirectoryName(package)!, "package-ownership." + Guid.NewGuid().ToString("N") + ".tmp");
        File.Copy(receipt, owned);
        File.WriteAllText(malformed, "unverified");
        var data = JsonNode.Parse(File.ReadAllText(receipt))!;
        data["projectPath"] = Path.Combine(fixture.Root, "Other.csproj");
        File.WriteAllText(foreign, data.ToJsonString());
        File.Copy(receipt, external);
        var retained = Snapshot(malformed, foreign, external);
        var clean = await fixture.BuildAsync(project, "Clean");
        clean.Passed();
        Assert.Contains("warning TG3202", clean.Log);
        Assert.False(File.Exists(owned));
        Assert.False(File.Exists(receipt));
        Assert.False(File.Exists(package));
        AssertUnchanged(retained);
    }

    [Fact]
    public async Task CleanupDeletionFailure_IsVisibleAndCanRecoverWhileOwnershipStillMatches()
    {
        Assert.True(OperatingSystem.IsWindows(), "This native read-only-file failure requires Windows certification.");
        var project = CreateRoot();
        var package = Destination(project, "external");
        Settings(project, ("BicepTypeGenerationOutputPath", package));
        await fixture.RestoreAsync(project);
        (await fixture.BuildAsync(project)).Passed();
        var receipt = State(project, "net10.0", "package-ownership.json");
        var before = Snapshot(package, receipt, Carrier(project, "net10.0"));
        File.SetAttributes(package, File.GetAttributes(package) | FileAttributes.ReadOnly);
        try
        {
            var failed = await fixture.BuildAsync(project, "Clean");
            Assert.NotEqual(0, failed.ExitCode);
            Assert.Contains("TG3101", failed.Log);
            AssertCleanupOnly(failed);
            AssertUnchanged(before);
        }
        finally { File.SetAttributes(package, File.GetAttributes(package) & ~FileAttributes.ReadOnly); }
        (await fixture.BuildAsync(project, "Clean")).Passed();
        Assert.False(File.Exists(package));
        Assert.False(File.Exists(receipt));
    }

    [Theory]
    [InlineData("before-archive")]
    [InlineData("replace-receipt")]
    [InlineData("first-receipt")]
    public async Task NativePublicationFailures_RespectTheTwoCommitBoundary(string stage)
    {
        Assert.True(OperatingSystem.IsWindows(), "This native atomic-replacement failure requires Windows certification.");
        var project = CreateRoot();
        var previousPackage = Destination(project, "external");
        Settings(project, ("BicepTypeGenerationOutputPath", previousPackage));
        await fixture.RestoreAsync(project);
        (await fixture.BuildAsync(project)).Passed();
        var receipt = State(project, "net10.0", "package-ownership.json");
        var before = Snapshot(previousPackage, receipt);
        var destination = stage == "first-receipt" ? Destination(project, "external") : previousPackage;
        Settings(project, ("BicepExtensionVersion", "2.0"), ("BicepTypeGenerationOutputPath", destination));
        var blocked = stage == "before-archive" ? previousPackage : receipt;
        File.SetAttributes(blocked, File.GetAttributes(blocked) | FileAttributes.ReadOnly);
        try
        {
            var failed = await fixture.BuildAsync(project);
            Assert.NotEqual(0, failed.ExitCode);
            Assert.Contains("TG3203", failed.Log);
            Assert.Contains("Archive committed: " + (stage == "before-archive" ? "False" : "True"), failed.Log);
            Assert.Empty(Observe(failed, "Root", project));
            Assert.Equal(before[receipt].Bytes, File.ReadAllBytes(receipt));
            Assert.Equal(before[receipt].Time, File.GetLastWriteTimeUtc(receipt));
            if (stage == "before-archive") { AssertUnchanged(before); }
            else
            {
                Assert.Equal("2.0", ReadArchive(destination).Index.GetProperty("settings").GetProperty("version").GetString());
                var committed = Snapshot(destination, receipt);
                foreach (var target in new[] { "Build", "Clean", "Rebuild" })
                {
                    var rejected = await fixture.BuildAsync(project, target);
                    Assert.NotEqual(0, rejected.ExitCode);
                    Assert.Contains("TG3202", rejected.Log);
                    Assert.Empty(Observe(rejected, "Root", project));
                    AssertUnchanged(committed);
                }
            }
        }
        finally { File.SetAttributes(blocked, File.GetAttributes(blocked) & ~FileAttributes.ReadOnly); }
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(receipt)!, "package-ownership.*.tmp"));
    }

    private (string Root, string Shared) CreateMultiTargetRoot()
    {
        var graph = new ProjectGraphFixture(fixture);
        var root = graph.Create("Extension", "net10.0;netstandard2.0");
        var shared = graph.Create("Shared", "netstandard2.0", resource: "Shared");
        Source(root, """
            using Azure.Deployments.Extensibility.TypeGeneration.Attributes;
            namespace Extension;
            #if NET10_0
            [ResourceType("RootModern", "v1")]
            #else
            [ResourceType("RootPortable", "v1")]
            #endif
            public class Model { public string? Value { get; set; } }
            """);
        Reference(root, shared); Root(root);
        return (root, shared);
    }

    private string Destination(string project, string location) => location switch
    {
        "default" => State(project, "net10.0", "types.tgz"),
        "intermediate" => Path.Combine(Intermediate(project, "net10.0"), "custom.tgz"),
        "in-project" => Path.Combine(Path.GetDirectoryName(project)!, "artifacts", "types.tgz"),
        _ => Path.Combine(fixture.Root, Guid.NewGuid().ToString("N"), "types.tgz"),
    };

    private static void AssertReceipt(string project, string framework, string package)
    {
        var bytes = File.ReadAllBytes(State(project, framework, "package-ownership.json"));
        Assert.False(bytes.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf }));
        using var document = JsonDocument.Parse(bytes);
        var receipt = document.RootElement;
        Assert.Equal(["archiveSha256", "intermediateDirectory", "packagePath", "projectPath", "targetFramework", "version"],
            receipt.EnumerateObject().Select(value => value.Name).Order(StringComparer.Ordinal));
        Assert.Equal(1, receipt.GetProperty("version").GetInt32());
        Assert.Equal(project, receipt.GetProperty("projectPath").GetString());
        Assert.Equal(framework, receipt.GetProperty("targetFramework").GetString());
        Assert.Equal(Intermediate(project, framework), receipt.GetProperty("intermediateDirectory").GetString());
        Assert.Equal(package, receipt.GetProperty("packagePath").GetString());
        Assert.Equal(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(package))).ToLowerInvariant(), receipt.GetProperty("archiveSha256").GetString());
    }

    private static void AssertCleanupOnly(PackageBuildResult result)
    {
        foreach (var task in new[] { "Csc", "BicepTypeGenerationVerifyContribution", "BicepTypeGenerationCompleteProjectBuild",
            "BicepTypeGenerationCombineArtifacts", "BicepTypeGenerationGeneratePackage", "BicepTypeGenerationCaptureContext" })
        { Assert.Equal(0, result.Count(task)); }
    }

    private static void AssertNotTracked(PackageBuildResult result, string project, string framework, string package)
    {
        var receipt = State(project, framework, "package-ownership.json");
        var output = Assert.Single(Observe(result, "Root", project), item => item.Framework == framework);
        Assert.DoesNotContain(package, output.FileWrites);
        Assert.DoesNotContain(receipt, output.FileWrites);
        var persisted = File.ReadAllLines(Path.Combine(Intermediate(project, framework), Path.GetFileName(project) + ".FileListAbsolute.txt"));
        Assert.DoesNotContain(package, persisted);
        Assert.DoesNotContain(receipt, persisted);
    }

    private static Dictionary<string, (byte[] Bytes, DateTime Time)> Snapshot(params string[] paths) =>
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
