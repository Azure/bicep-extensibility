// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Text;
using System.Xml.Linq;
using Azure.Deployments.Extensibility.TypeGeneration.Manifest;
using Azure.Deployments.Extensibility.TypeGeneration.Tests.Support;
using Bicep.TypeGeneration.MSBuild.Artifacts;
using Xunit;
using static Azure.Deployments.Extensibility.TypeGeneration.Tests.Support.ProductionPackageFixture;

namespace Azure.Deployments.Extensibility.TypeGeneration.Tests.Integration;

[Trait("Category", "Integration")]
public class ProductionPackageTests(ProductionPackageFixture fixture) : IClassFixture<ProductionPackageFixture>
{
    [Theory]
    [InlineData("net10.0", true)]
    [InlineData("netstandard2.0", true)]
    [InlineData("net10.0", false)]
    [InlineData("netstandard2.0", false)]
    public async Task InstalledPackage_ProducesAndReusesExactLocalArtifacts(string framework, bool authoring)
    {
        var project = await fixture.CreateAsync(framework, authoring);
        var first = await fixture.BuildAsync(project);
        first.Passed();
        Assert.Equal(1, first.Count("Csc"));
        Assert.Equal(1, first.Count("BicepTypeGenerationVerifyContribution"));
        Assert.Equal(1, first.Count("BicepTypeGenerationCompleteProjectBuild"));
        var paths = ArtifactFiles(project, framework);
        var before = Snapshot(paths);
        var payload = ReadContribution(project, framework);
        var decoded = new TypeGenerationManifestCodec().DecodeForProduction(payload.PayloadUtf8.AsMemory(), fixture.Version);
        Assert.Equal(authoring ? 1 : 0, decoded.Contribution.ResourceTypes.Length);
        Assert.Equal(framework, decoded.Header.Project.TargetFramework);
        Assert.Equal(TypeGenerationManifestCodec.BuildVariantKey([KeyValuePair.Create("Configuration", "Release")]), decoded.Header.Project.BuildVariantKey);
        var carrier = Carrier(project, framework);
        Assert.Contains($"TGTEST_DESCRIPTOR|{framework}|{carrier}|{carrier}|{payload.DeclaredContentHash}|", first.Log);
        Assert.False(File.Exists(State(project, framework, "compilation.pending")));
        var second = await fixture.BuildAsync(project);
        second.Passed();
        Assert.Equal(0, second.Count("Csc"));
        Assert.Equal(1, second.Count("BicepTypeGenerationVerifyContribution"));
        AssertSnapshot(before, paths);
        var writes = File.ReadAllLines(Path.Combine(Intermediate(project, framework), "Consumer.csproj.FileListAbsolute.txt"));
        Assert.Contains(carrier, writes);
        Assert.Contains(State(project, framework, "producer-context.json"), writes);
        Assert.DoesNotContain(writes, path => path.EndsWith("types.tgz", StringComparison.Ordinal) ||
            path.EndsWith("package-ownership.json", StringComparison.Ordinal) || path.EndsWith("compilation.pending", StringComparison.Ordinal));
        Assert.Equal(["producer-context.json"], Directory.GetFiles(Path.GetDirectoryName(State(project, framework, "producer-context.json"))!).Select(Path.GetFileName));
        Assert.DoesNotContain(Directory.GetFiles(Path.Combine(Path.GetDirectoryName(project)!, "bin", "Release", framework)),
            path => Path.GetFileName(path).StartsWith("Bicep.TypeGeneration.", StringComparison.Ordinal));
        Assert.Contains(fixture.Cache, File.ReadAllText(Path.Combine(Path.GetDirectoryName(project)!, "obj", "project.assets.json")).Replace("\\\\", "\\", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("net10.0")]
    [InlineData("netstandard2.0")]
    public async Task MissingStampPendingAndMethodEdits_UseNormalCompilerRecovery(string framework)
    {
        var project = await fixture.CreateAsync(framework);
        (await fixture.BuildAsync(project)).Passed();
        foreach (var missing in new[] { Carrier(project, framework), State(project, framework, "producer-context.json") })
        {
            File.Delete(missing);
            var recovered = await fixture.BuildAsync(project);
            recovered.Passed();
            Assert.Equal(1, recovered.Count("Csc"));
            var reused = await fixture.BuildAsync(project);
            reused.Passed();
            Assert.Equal(0, reused.Count("Csc"));
        }
        foreach (var marker in new[] { "Bicep.TypeGeneration.PendingCompilation.v1\n", "malformed previous attempt" })
        {
            File.WriteAllText(State(project, framework, "compilation.pending"), marker);
            var recovered = await fixture.BuildAsync(project);
            recovered.Passed();
            Assert.Equal(1, recovered.Count("Csc"));
            Assert.False(File.Exists(State(project, framework, "compilation.pending")));
        }
        File.AppendAllText(State(project, framework, "producer-context.json"), "changed");
        var changedStamp = await fixture.BuildAsync(project);
        changedStamp.Passed();
        Assert.Equal(1, changedStamp.Count("Csc"));

        var before = ReadContribution(project, framework).DeclaredContentHash;
        var mvid = ReadMarker(project, framework).AssemblyMvid;
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(project)!, "Other.cs"), "public static class Other { public static int Value() => 2; }");
        var method = await fixture.BuildAsync(project);
        method.Passed();
        Assert.Equal(1, method.Count("Csc"));
        Assert.Equal(before, ReadContribution(project, framework).DeclaredContentHash);
        Assert.NotEqual(mvid, ReadMarker(project, framework).AssemblyMvid);
        var third = await fixture.BuildAsync(project);
        third.Passed();
        Assert.Equal(0, third.Count("Csc"));

        var variant = await fixture.BuildAsync(project, "Build", "-p:FixtureVariant=second");
        variant.Passed();
        Assert.Equal(1, variant.Count("Csc"));
        var repeated = await fixture.BuildAsync(project, "Build", "-p:FixtureVariant=second");
        repeated.Passed();
        Assert.Equal(0, repeated.Count("Csc"));
        Assert.NotEqual(before, ReadContribution(project, framework).DeclaredContentHash);
    }

    [Theory]
    [InlineData("net10.0")]
    [InlineData("netstandard2.0")]
    public async Task FailedCompilation_LeavesPendingAndNeverVerifiesOldMatchingFiles(string framework)
    {
        var project = await fixture.CreateAsync(framework);
        (await fixture.BuildAsync(project)).Passed();
        var previous = ReadMarker(project, framework);
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(project)!, "Other.cs"), "public class Broken { public int Value => MissingName; }");
        var failed = await fixture.BuildAsync(project);
        Assert.NotEqual(0, failed.ExitCode);
        Assert.Equal(1, failed.Count("Csc"));
        Assert.Equal(0, failed.Count("BicepTypeGenerationVerifyContribution"));
        Assert.DoesNotContain("TGTEST_DESCRIPTOR|", failed.Log);
        Assert.True(File.Exists(State(project, framework, "compilation.pending")));
        Assert.Equal(previous, ReadMarker(project, framework));
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(project)!, "Other.cs"), "public class Fixed { }");
        var repaired = await fixture.BuildAsync(project);
        repaired.Passed();
        Assert.Equal(1, repaired.Count("Csc"));
        Assert.False(File.Exists(State(project, framework, "compilation.pending")));
    }

    [Theory]
    [InlineData("net10.0")]
    [InlineData("netstandard2.0")]
    public async Task TimestampPreservingTampering_IsRejectedEvenWhenCompilerSkips(string framework)
    {
        var project = await fixture.CreateAsync(framework);
        (await fixture.BuildAsync(project)).Passed();
        foreach (var kind in new[] { "carrier", "dll", "reference" })
        {
            var path = kind == "carrier" ? Carrier(project, framework) : Path.Combine(Intermediate(project, framework), "Consumer.dll");
            var time = File.GetLastWriteTimeUtc(path);
            if (kind == "reference")
            {
                File.Copy(Path.Combine(Intermediate(project, framework), "refint", "Consumer.dll"), path, overwrite: true);
            }
            else
            {
                var bytes = File.ReadAllBytes(path);
                var digest = Encoding.UTF8.GetBytes(ReadContribution(project, framework).DeclaredContentHash);
                var offset = bytes.AsSpan().IndexOf(digest);
                Assert.True(offset >= 0);
                bytes[offset + 7] = bytes[offset + 7] == (byte)'a' ? (byte)'b' : (byte)'a';
                File.WriteAllBytes(path, bytes);
            }
            File.SetLastWriteTimeUtc(path, time);
            var failed = await fixture.BuildAsync(project);
            Assert.NotEqual(0, failed.ExitCode);
            Assert.Equal(0, failed.Count("Csc"));
            Assert.Equal(1, failed.Count("BicepTypeGenerationVerifyContribution"));
            Assert.DoesNotContain("TGTEST_DESCRIPTOR|", failed.Log);
            Assert.True(File.Exists(State(project, framework, "compilation.pending")));
            var recovered = await fixture.BuildAsync(project);
            recovered.Passed();
            Assert.Equal(1, recovered.Count("Csc"));
        }
    }

    [Theory]
    [InlineData("embedded")]
    [InlineData("outside-generated")]
    [InlineData("generated-state-overlap")]
    [InlineData("disabled-config")]
    [InlineData("missing-analyzer")]
    [InlineData("overridden-context")]
    [InlineData("global-emission")]
    [InlineData("local-emission")]
    [InlineData("global-formal")]
    [InlineData("global-root")]
    [InlineData("global-carrier")]
    [InlineData("global-stamp")]
    [InlineData("global-uptodate")]
    [InlineData("reference-only")]
    public async Task InvalidCompilerSetup_FailsBeforeCompilation(string scenario)
    {
        var properties = scenario switch
        {
            "embedded" => "<DebugType>embedded</DebugType>",
            "outside-generated" => "<CompilerGeneratedFilesOutputPath>outside</CompilerGeneratedFilesOutputPath>",
            "generated-state-overlap" => "<CompilerGeneratedFilesOutputPath>obj\\Release\\net10.0\\bicep-type-generation</CompilerGeneratedFilesOutputPath>",
            "disabled-config" => "<GenerateMSBuildEditorConfigFile>false</GenerateMSBuildEditorConfigFile>",
            "reference-only" => "<ProduceOnlyReferenceAssembly>true</ProduceOnlyReferenceAssembly>",
            "local-emission" => "<EmitCompilerGeneratedFiles>false</EmitCompilerGeneratedFiles>",
            _ => "",
        };
        var project = await fixture.CreateAsync("net10.0", extraProperties: properties);
        var directory = Path.GetDirectoryName(project)!;
        if (scenario == "missing-analyzer")
        {
            AppendHook(project, new XElement("Target", new XAttribute("Name", "RemoveGeneratorForTest"),
                new XAttribute("BeforeTargets", "PrepareBicepTypeGenerationCompilation"),
                new XElement("ItemGroup", new XElement("Analyzer", new XAttribute("Remove", "$(_BicepTypeGenerationGeneratorPath)")))));
        }
        if (scenario == "overridden-context")
        {
            File.WriteAllText(Path.Combine(directory, "Override.globalconfig"), "is_global = true\nglobal_level = 999\nbuild_property.BicepTypeGenerationFormalBuild = false\n");
            AppendHook(project, new XElement("ItemGroup", new XElement("GlobalAnalyzerConfigFiles", new XAttribute("Include", "Override.globalconfig"))));
        }
        var arguments = scenario switch
        {
            "global-emission" => new[] { "-p:EmitCompilerGeneratedFiles=false" },
            "global-formal" => ["-p:BicepTypeGenerationFormalBuild=true"],
            "global-root" => ["-p:BicepTypeGenerationEnabled=true"],
            "global-carrier" => ["-p:BicepTypeGenerationCarrierPath=Model.cs"],
            "global-stamp" => ["-p:BicepTypeGenerationProducerContextPath=Model.cs"],
            "global-uptodate" => ["-p:DisableFastUpToDateCheck=false"],
            _ => [],
        };
        var failed = await fixture.BuildAsync(project, "Build", arguments);
        Assert.NotEqual(0, failed.ExitCode);
        Assert.Contains("TG3101", failed.Log);
        var reason = scenario switch
        {
            "embedded" => "DebugType=embedded",
            "outside-generated" => "Generated files must be inside",
            "generated-state-overlap" => "must not overlap",
            "disabled-config" => "SDK-generated analyzer config",
            "missing-analyzer" => "exact installed Type Generation analyzer",
            "overridden-context" => "overrides a reserved Type Generation setting",
            "global-emission" => "Global property 'EmitCompilerGeneratedFiles' conflicts",
            "local-emission" => "requires generated-file emission",
            "global-uptodate" => "Global property 'DisableFastUpToDateCheck' conflicts",
            "reference-only" => "normal emitting formal",
            _ => "must not be supplied as a global property",
        };
        Assert.Contains(reason, failed.Log);
        Assert.Equal(0, failed.Count("Csc"));
        Assert.DoesNotContain("TGTEST_DESCRIPTOR|", failed.Log);
        Assert.True(File.Exists(Path.Combine(directory, "Model.cs")));
    }

    [Theory]
    [InlineData("Build")]
    [InlineData("Clean")]
    [InlineData("Rebuild")]
    public async Task SharedIntermediate_IsRejectedBeforeAnyInnerDeletion(string target)
    {
        var project = await fixture.CreateAsync("net10.0;netstandard2.0", extraProperties: "<AppendTargetFrameworkToOutputPath>false</AppendTargetFrameworkToOutputPath>");
        var sentinel = Path.Combine(Path.GetDirectoryName(project)!, "obj", "Release", "bicep-type-generation", "types.tgz");
        Directory.CreateDirectory(Path.GetDirectoryName(sentinel)!);
        File.WriteAllText(sentinel, "unrelated sentinel");
        var before = Snapshot([sentinel]);
        var failed = await fixture.BuildAsync(project, target);
        Assert.NotEqual(0, failed.ExitCode);
        Assert.Equal(0, failed.Count("Csc"));
        Assert.Equal(0, failed.Count("BicepTypeGenerationCleanArtifacts"));
        AssertSnapshot(before, [sentinel]);
        Assert.True(failed.Targets.ContainsKey(target == "Build" ? "ValidateBicepTypeGenerationOuterBuildPlans" : "ValidateBicepTypeGenerationOuterCleanPlans"));
    }

    [Fact]
    public async Task MultiTargetCleanAndRebuild_PreserveOtherGeneratorsAndDoNotCompileDuringClean()
    {
        var project = await fixture.CreateAsync("net10.0;netstandard2.0");
        var first = await fixture.BuildAsync(project);
        first.Passed();
        Assert.Equal(2, first.Count("Csc"));
        foreach (var framework in new[] { "net10.0", "netstandard2.0" })
        {
            var other = Path.Combine(Intermediate(project, framework), "generated", "OtherGenerator", "Keep.g.cs");
            Directory.CreateDirectory(Path.GetDirectoryName(other)!);
            File.WriteAllText(other, "// not owned");
            File.WriteAllText(State(project, framework, "compilation.pending"), "interrupted");
            File.WriteAllText(State(project, framework, "producer-context." + Guid.NewGuid().ToString("N") + ".tmp"), "abandoned");
            File.WriteAllText(State(project, framework, "types.tgz"), "reserved default slot");
            File.WriteAllText(State(project, framework, "package-ownership.json"), "historical receipt; do not follow");
        }
        var clean = await fixture.BuildAsync(project, "Clean");
        clean.Passed();
        Assert.Equal(0, clean.Count("Csc"));
        Assert.Equal(0, clean.Count("BicepTypeGenerationVerifyContribution"));
        Assert.Equal(0, clean.Count("BicepTypeGenerationCaptureContext"));
        Assert.True(clean.Targets.ContainsKey("ValidateBicepTypeGenerationOuterCleanPlans"));
        Assert.False(clean.Targets.ContainsKey("ValidateBicepTypeGenerationOuterBuildPlans"));
        foreach (var framework in new[] { "net10.0", "netstandard2.0" })
        {
            Assert.False(File.Exists(Carrier(project, framework)));
            Assert.False(File.Exists(State(project, framework, "producer-context.json")));
            Assert.False(File.Exists(State(project, framework, "compilation.pending")));
            Assert.False(File.Exists(State(project, framework, "types.tgz")));
            Assert.True(File.Exists(State(project, framework, "package-ownership.json")));
            Assert.True(File.Exists(Path.Combine(Intermediate(project, framework), "generated", "OtherGenerator", "Keep.g.cs")));
        }
        var rebuilt = await fixture.BuildAsync(project, "Rebuild");
        rebuilt.Passed();
        Assert.Equal(2, rebuilt.Count("Csc"));
        Assert.Equal(2, rebuilt.Count("BicepTypeGenerationVerifyContribution"));
    }

    [Theory]
    [InlineData("net10.0")]
    [InlineData("netstandard2.0")]
    public async Task DesignTimeAndSkippedEmission_DoNotAuthorizeFormalArtifacts(string framework)
    {
        var project = await fixture.CreateAsync(framework);
        (await fixture.BuildAsync(project)).Passed();
        var paths = ArtifactFiles(project, framework);
        var before = Snapshot(paths);
        var diagnostic = await fixture.BuildAsync(project, "Compile", "-p:DesignTimeBuild=true", "-p:BuildingProject=false", "-p:SkipCompilerExecution=true");
        diagnostic.Passed();
        Assert.Equal(0, diagnostic.Count("BicepTypeGenerationPrepareCompilation"));
        Assert.Equal(0, diagnostic.Count("BicepTypeGenerationVerifyContribution"));
        AssertSnapshot(before, paths);
        Assert.False(File.Exists(State(project, framework, "compilation.pending")));
        foreach (var mode in new[] { "-p:SkipCompilerExecution=true", "-p:BuildingProject=false", "-p:DesignTimeBuild=true" })
        {
            var skipped = await fixture.BuildAsync(project, "Build", mode);
            Assert.NotEqual(0, skipped.ExitCode);
            Assert.Contains("normal participating Build must enter the emitting compiler path", skipped.Log);
            Assert.DoesNotContain("TGTEST_DESCRIPTOR|", skipped.Log);
            AssertSnapshot(before, paths);
        }
    }

    [Fact]
    public async Task SuppressedAuthoringErrors_StillCannotVerifyAStaleCarrier()
    {
        var project = await fixture.CreateAsync("net10.0", extraProperties: "<NoWarn>TG1501</NoWarn>");
        (await fixture.BuildAsync(project)).Passed();
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(project)!, "Model.cs"), """
            using Azure.Deployments.Extensibility.TypeGeneration.Attributes;
            [ResourceType("Sample")]
            public class Sample { public double Bad { get; set; } }
            """);
        var failed = await fixture.BuildAsync(project);
        Assert.NotEqual(0, failed.ExitCode);
        Assert.Equal(1, failed.Count("BicepTypeGenerationVerifyContribution"));
        Assert.True(File.Exists(State(project, "net10.0", "compilation.pending")));
        Assert.DoesNotContain("TGTEST_DESCRIPTOR|", failed.Log);
    }

    [Fact]
    public async Task IncludingAnOldCarrierAsAuthorSource_IsRejectedBeforeCompilation()
    {
        var project = await fixture.CreateAsync("net10.0");
        (await fixture.BuildAsync(project)).Passed();
        AppendHook(project, new XElement("ItemGroup", new XElement("Compile", new XAttribute("Include", Carrier(project, "net10.0")))));
        var failed = await fixture.BuildAsync(project);
        Assert.NotEqual(0, failed.ExitCode);
        Assert.Equal(0, failed.Count("Csc"));
        Assert.Contains("included as author Compile input", failed.Log);
    }

    [Fact]
    public async Task StampCommitFailure_KeepsPendingAndTheOldStamp()
    {
        Assert.True(OperatingSystem.IsWindows(), "This replacement failure test requires the certified Windows filesystem behavior.");
        var project = await fixture.CreateAsync("net10.0");
        (await fixture.BuildAsync(project)).Passed();
        var stamp = State(project, "net10.0", "producer-context.json");
        var before = Snapshot([stamp, Path.Combine(Intermediate(project, "net10.0"), "Consumer.dll")]);
        File.SetAttributes(stamp, File.GetAttributes(stamp) | FileAttributes.ReadOnly);
        try
        {
            var failed = await fixture.BuildAsync(project, "Build", "-p:FixtureVariant=changed");
            Assert.NotEqual(0, failed.ExitCode);
            Assert.Equal(0, failed.Count("Csc"));
            AssertSnapshot(before, [stamp, Path.Combine(Intermediate(project, "net10.0"), "Consumer.dll")]);
            Assert.False(File.Exists(Carrier(project, "net10.0")));
            Assert.True(File.Exists(State(project, "net10.0", "compilation.pending")));
        }
        finally
        {
            File.SetAttributes(stamp, FileAttributes.Normal);
        }
        var recovered = await fixture.BuildAsync(project, "Build", "-p:FixtureVariant=changed");
        recovered.Passed();
        Assert.Equal(1, recovered.Count("Csc"));
    }

    [Fact]
    public async Task RequiredGeneratorDependency_IsNotTakenFromApplicationReferences()
    {
        var project = await fixture.CreateAsync("netstandard2.0", authoring: false, extraProperties: "<NoWarn>CS8785;CS8034</NoWarn>");
        var dependency = Path.Combine(fixture.Cache, "bicep.typegeneration.build", fixture.Version, "analyzers", "dotnet", "cs",
            "Azure.Deployments.Extensibility.TypeGeneration.Sdk.dll");
        var backup = dependency + ".test-backup";
        File.Move(dependency, backup);
        try
        {
            var failed = await fixture.BuildAsync(project);
            Assert.NotEqual(0, failed.ExitCode);
            Assert.True(File.Exists(State(project, "netstandard2.0", "compilation.pending")));
            Assert.DoesNotContain("TGTEST_DESCRIPTOR|", failed.Log);
        }
        finally
        {
            File.Move(backup, dependency);
        }
        var recovered = await fixture.BuildAsync(project);
        recovered.Passed();
        Assert.Equal(1, recovered.Count("Csc"));
    }

    [Fact]
    public async Task SharedCompiler_LoadsTheInstalledPortableClosure()
    {
        var project = await fixture.CreateAsync("net10.0;netstandard2.0", extraProperties: "<UseSharedCompilation>true</UseSharedCompilation>");
        var built = await fixture.BuildAsync(project);
        built.Passed();
        Assert.Equal(2, built.Count("Csc"));
        Assert.Equal(2, built.Count("BicepTypeGenerationVerifyContribution"));
    }

    [Theory]
    [InlineData("Verified")]
    [InlineData("Descriptor")]
    [InlineData("Cancel")]
    public async Task VerificationInterruption_CannotExposeAnItemOrCloseTheAttempt(string stage)
    {
        var project = await fixture.CreateAsync("net10.0");
        AppendHook(project, new XElement("UsingTask", new XAttribute("TaskName", "VerificationFaultTask"),
            new XAttribute("AssemblyFile", fixture.Inspector)));
        AppendHook(project, new XElement("Target", new XAttribute("Name", "InterruptVerificationForTest"),
            new XAttribute("BeforeTargets", "VerifyBicepTypeGenerationContribution"),
            new XElement("VerificationFaultTask",
                new XAttribute("ProjectPath", "$(MSBuildProjectFullPath)"),
                new XAttribute("Plan", "@(_BicepTypeGenerationOutputPlan)"),
                new XAttribute("ExpectedStampBase64", "$(_BicepTypeGenerationExpectedStampBase64)"),
                new XAttribute("IntermediateAssembly", "@(IntermediateAssembly)"),
                new XAttribute("Stage", stage))));
        var failed = await fixture.BuildAsync(project);
        Assert.NotEqual(0, failed.ExitCode);
        Assert.Contains("TGTEST_CHECKPOINT|" + (stage == "Cancel" ? "Verified" : stage), failed.Log);
        Assert.DoesNotContain("TGTEST_DESCRIPTOR|", failed.Log);
        Assert.True(File.Exists(State(project, "net10.0", "compilation.pending")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RootFailureAndPublication_PreserveUnownedFiles(bool insideIntermediate)
    {
        var project = await fixture.CreateAsync("net10.0");
        var directory = Path.GetDirectoryName(project)!;
        var destination = insideIntermediate ? Path.Combine(Intermediate(project, "net10.0"), "unowned.tgz") :
            Path.Combine(fixture.Root, "unowned." + Guid.NewGuid().ToString("N") + ".tgz");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.WriteAllText(destination, "author-owned file");
        var before = Snapshot([destination]);
        new XDocument(new XElement("Project", new XElement("PropertyGroup",
            new XElement("BicepTypeGenerationEnabled", "true"), new XElement("BicepTypeGenerationOutputPath", destination))))
            .Save(Path.Combine(directory, "Settings.props"));
        var failed = await fixture.BuildAsync(project);
        Assert.NotEqual(0, failed.ExitCode);
        Assert.Contains("TG1001", failed.Log);
        AssertSnapshot(before, [destination]);
        var writes = File.ReadAllLines(Path.Combine(Intermediate(project, "net10.0"), "Consumer.csproj.FileListAbsolute.txt"));
        Assert.DoesNotContain(destination, writes);
        new XDocument(new XElement("Project", new XElement("PropertyGroup",
            new XElement("BicepTypeGenerationEnabled", "true"), new XElement("BicepTypeGenerationOutputPath", destination),
            new XElement("BicepExtensionName", "Example"), new XElement("BicepExtensionVersion", "1"))))
            .Save(Path.Combine(directory, "Settings.props"));
        var unowned = await fixture.BuildAsync(project);
        Assert.NotEqual(0, unowned.ExitCode);
        Assert.Contains("TG3202", unowned.Log);
        AssertSnapshot(before, [destination]);
        var clean = await fixture.BuildAsync(project, "Clean");
        Assert.NotEqual(0, clean.ExitCode);
        Assert.Contains("Cannot establish ownership", clean.Log);
        AssertSnapshot(before, [destination]);
    }

    [Fact]
    [Trait("Scenario", "PackageUpgrade")]
    public async Task PackageUpgrade_ChangesProducerVersionThroughNormalCompilation()
    {
        var project = await fixture.CreateAsync("net10.0;netstandard2.0");
        (await fixture.BuildAsync(project)).Passed();
        var stamps = new[] { "net10.0", "netstandard2.0" }.Select(framework => File.ReadAllBytes(State(project, framework, "producer-context.json"))).ToArray();
        var version = await fixture.UpgradeVersionAsync();
        var document = XDocument.Load(project);
        document.Descendants("PackageReference").Single(item => (string?)item.Attribute("Include") == "Bicep.TypeGeneration.Build").SetAttributeValue("Version", version);
        document.Save(project);
        await fixture.RestoreAsync(project);
        var changed = await fixture.BuildAsync(project);
        changed.Passed();
        Assert.Equal(2, changed.Count("Csc"));
        var index = 0;
        foreach (var framework in new[] { "net10.0", "netstandard2.0" })
        {
            var carrier = ReadContribution(project, framework);
            var decoded = new TypeGenerationManifestCodec().DecodeForProduction(carrier.PayloadUtf8.AsMemory(), version);
            Assert.Equal(version, decoded.Header.ProducerVersion);
            Assert.False(stamps[index++].AsSpan().SequenceEqual(File.ReadAllBytes(State(project, framework, "producer-context.json"))));
        }
        var repeated = await fixture.BuildAsync(project);
        repeated.Passed();
        Assert.Equal(0, repeated.Count("Csc"));
        Assert.Equal(2, repeated.Count("BicepTypeGenerationVerifyContribution"));
    }

    [Fact]
    public async Task PendingRemovalFailure_DoesNotPublishAResult()
    {
        Assert.True(OperatingSystem.IsWindows(), "This file-attribute failure test requires Windows; other OS fault mechanisms need separate certification.");
        var project = await fixture.CreateAsync("net10.0");
        (await fixture.BuildAsync(project)).Passed();
        var pending = State(project, "net10.0", "compilation.pending");
        var hooks = Path.Combine(Path.GetDirectoryName(project)!, "Hooks.targets");
        var originalHooks = File.ReadAllText(hooks);
        AppendHook(project, new XElement("Target", new XAttribute("Name", "BlockPendingRemovalForTest"),
            new XAttribute("BeforeTargets", "VerifyBicepTypeGenerationContribution"),
            new XElement("Exec", new XAttribute("Command", $"dotnet \"{fixture.Inspector}\" readonly \"{pending}\""))));
        try
        {
            var failed = await fixture.BuildAsync(project);
            Assert.NotEqual(0, failed.ExitCode);
            Assert.Equal(1, failed.Count("BicepTypeGenerationVerifyContribution"));
            Assert.True(File.Exists(pending));
            Assert.DoesNotContain("TGTEST_DESCRIPTOR|", failed.Log);
        }
        finally
        {
            if (File.Exists(pending)) { File.SetAttributes(pending, FileAttributes.Normal); }
            File.WriteAllText(hooks, originalHooks);
        }
        var recovered = await fixture.BuildAsync(project);
        recovered.Passed();
        Assert.Equal(1, recovered.Count("Csc"));
    }

    private static void AppendHook(string project, XElement element)
    {
        var path = Path.Combine(Path.GetDirectoryName(project)!, "Hooks.targets");
        var document = XDocument.Load(path);
        document.Root!.Add(element);
        document.Save(path);
    }

    private static string[] ArtifactFiles(string project, string framework) =>
        [Carrier(project, framework), Path.Combine(Intermediate(project, framework), "Consumer.dll"), State(project, framework, "producer-context.json")];
    private static (byte[] Bytes, DateTime Time)[] Snapshot(string[] paths) =>
        paths.Select(path => (File.ReadAllBytes(path), File.GetLastWriteTimeUtc(path))).ToArray();
    private static void AssertSnapshot((byte[] Bytes, DateTime Time)[] before, string[] paths)
    {
        for (var index = 0; index < paths.Length; index++)
        {
            Assert.Equal(before[index].Bytes, File.ReadAllBytes(paths[index]));
            Assert.Equal(before[index].Time, File.GetLastWriteTimeUtc(paths[index]));
        }
    }
    private static TypeGenerationExtractedCarrier ReadContribution(string project, string framework) =>
        TypeGenerationManifestCarrier.Read(File.ReadAllBytes(Carrier(project, framework)));
    private static AssemblyManifestMarker ReadMarker(string project, string framework)
    {
        using var stream = File.OpenRead(Path.Combine(Intermediate(project, framework), "Consumer.dll"));
        return AssemblyManifestMarkerReader.Read(stream);
    }
}
