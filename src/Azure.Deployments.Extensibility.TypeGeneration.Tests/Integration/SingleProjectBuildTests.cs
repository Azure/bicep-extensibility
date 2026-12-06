// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Text.Json;
using System.Xml.Linq;
using Azure.Deployments.Extensibility.TypeGeneration.Tests.Support;
using Xunit;
using static Azure.Deployments.Extensibility.TypeGeneration.Tests.Support.ProductionPackageFixture;
using static Azure.Deployments.Extensibility.TypeGeneration.Tests.Support.TypePackageTestReader;

namespace Azure.Deployments.Extensibility.TypeGeneration.Tests.Integration;

[Trait("Category", "Integration")]
public class SingleProjectBuildTests(ProductionPackageFixture fixture) : IClassFixture<ProductionPackageFixture>
{
    [Theory]
    [InlineData("net10.0")]
    [InlineData("netstandard2.0")]
    public async Task NormalBuild_PublishesTheCompleteSingleProjectPackageAndReusesIt(string framework)
    {
        var project = await fixture.CreateRootAsync(framework);
        var first = await fixture.BuildAsync(project);
        first.Passed();
        Assert.Equal(1, first.Count("Csc"));
        Assert.Equal(1, first.Count("BicepTypeGenerationVerifyContribution"));
        Assert.Equal(1, first.Count("BicepTypeGenerationValidateLocalArtifact"));
        Assert.Equal(1, first.Count("BicepTypeGenerationGeneratePackage"));
        Assert.False(first.Targets.ContainsKey("GetBicepTypeGenerationContributionArtifacts"));
        var output = PackageOutput(first);
        Assert.True(output.Changed);
        Assert.Equal(project, output.ProjectPath);
        Assert.Equal(framework, output.TargetFramework);
        Assert.Equal(State(project, framework, "types.tgz"), output.Path);
        AssertPackage(output.Path);
        var files = new[] { output.Path, Carrier(project, framework), State(project, framework, "producer-context.json"),
            Path.Combine(Intermediate(project, framework), "Consumer.dll") };
        var snapshot = Snapshot(files);
        var second = await fixture.BuildAsync(project);
        second.Passed();
        Assert.Equal(0, second.Count("Csc"));
        Assert.Equal(1, second.Count("BicepTypeGenerationVerifyContribution"));
        Assert.Equal(1, second.Count("BicepTypeGenerationGeneratePackage"));
        Assert.False(PackageOutput(second).Changed);
        AssertSnapshot(snapshot, files);
        AssertOutsideFileWrites(first, project, framework, output.Path);
        AssertOutsideFileWrites(second, project, framework, output.Path);
        Assert.False(File.Exists(State(project, framework, "package-ownership.json")));
    }

    [Theory]
    [InlineData("net10.0")]
    [InlineData("netstandard2.0")]
    public async Task ArtifactDeletionAndLegacyJson_UseOnlyTheCurrentCompilerArtifacts(string framework)
    {
        var project = await fixture.CreateRootAsync(framework);
        var first = await fixture.BuildAsync(project);
        first.Passed();
        var package = PackageOutput(first).Path;
        var original = Snapshot([package]);
        File.Delete(package);
        var missingPackage = await fixture.BuildAsync(project);
        missingPackage.Passed();
        Assert.Equal(0, missingPackage.Count("Csc"));
        Assert.True(PackageOutput(missingPackage).Changed);
        Assert.Equal(original[0].Bytes, File.ReadAllBytes(package));
        File.WriteAllText(package, "corrupt default output");
        var corruptPackage = await fixture.BuildAsync(project);
        corruptPackage.Passed();
        Assert.Equal(0, corruptPackage.Count("Csc"));
        Assert.True(PackageOutput(corruptPackage).Changed);
        Assert.Equal(original[0].Bytes, File.ReadAllBytes(package));
        File.Delete(Carrier(project, framework));
        var missingCarrier = await fixture.BuildAsync(project);
        missingCarrier.Passed();
        Assert.Equal(1, missingCarrier.Count("Csc"));
        Assert.Equal(1, missingCarrier.Count("BicepTypeGenerationVerifyContribution"));
        Assert.False(PackageOutput(missingCarrier).Changed);
        var snapshot = Snapshot([package, Carrier(project, framework)]);
        var legacy = State(project, framework, "contribution.json");
        foreach (var contents in new string?[] { "{}", "not JSON", null })
        {
            if (contents is null) { File.Delete(legacy); } else { File.WriteAllText(legacy, contents); }
            var repeated = await fixture.BuildAsync(project);
            repeated.Passed();
            Assert.Equal(0, repeated.Count("Csc"));
            Assert.False(PackageOutput(repeated).Changed);
            AssertSnapshot(snapshot, [package, Carrier(project, framework)]);
        }
    }

    [Fact]
    public async Task RootMetadataAndSourcePositionChanges_HaveDifferentPublicationEffects()
    {
        var project = await fixture.CreateRootAsync("net10.0");
        var versionFile = Path.Combine(Path.GetDirectoryName(project)!, "RootVersion.txt");
        File.WriteAllText(versionFile, "1.2");
        Settings(project, "BicepExtensionVersion", "$([System.IO.File]::ReadAllText('$(MSBuildProjectDirectory)/RootVersion.txt'))");
        var first = await fixture.BuildAsync(project);
        first.Passed();
        var package = PackageOutput(first).Path;
        var producerFiles = new[] { Carrier(project, "net10.0"), State(project, "net10.0", "producer-context.json"),
            Path.Combine(Intermediate(project, "net10.0"), "Consumer.dll") };
        var producer = Snapshot(producerFiles);
        File.WriteAllText(versionFile, "1.3");
        var metadata = await fixture.BuildAsync(project);
        metadata.Passed();
        Assert.Equal(0, metadata.Count("Csc"));
        Assert.True(PackageOutput(metadata).Changed);
        AssertSnapshot(producer, producerFiles);
        Assert.Equal("1.3", ReadArchive(package).Index.GetProperty("settings").GetProperty("version").GetString());
        var archive = Snapshot([package]);
        var model = Path.Combine(Path.GetDirectoryName(project)!, "Model.cs");
        File.WriteAllText(model, "// Source positions changed; schema did not.\n\n" + File.ReadAllText(model));
        var positions = await fixture.BuildAsync(project);
        positions.Passed();
        Assert.Equal(1, positions.Count("Csc"));
        Assert.False(producer[0].Bytes.AsSpan().SequenceEqual(File.ReadAllBytes(producerFiles[0])));
        Assert.False(PackageOutput(positions).Changed);
        AssertSnapshot(archive, [package]);
    }

    [Theory]
    [InlineData("net10.0", "empty")]
    [InlineData("netstandard2.0", "empty")]
    [InlineData("net10.0", "no-sdk")]
    [InlineData("netstandard2.0", "no-sdk")]
    [InlineData("net10.0", "configuration")]
    [InlineData("netstandard2.0", "configuration")]
    [InlineData("net10.0", "unversioned")]
    [InlineData("netstandard2.0", "unversioned")]
    public async Task MinimalRoots_ProduceValidPackages(string framework, string scenario)
    {
        var project = await fixture.CreateRootAsync(framework, authoring: scenario != "no-sdk");
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(project)!, "Model.cs"), scenario switch
        {
            "configuration" => """
                using Azure.Deployments.Extensibility.TypeGeneration.Attributes;
                [BicepConfiguration] public class Configuration { public string? Organization { get; set; } }
                """,
            "unversioned" => """
                using Azure.Deployments.Extensibility.TypeGeneration.Attributes;
                [ResourceType("Simple")] public class Simple { public string? Value { get; set; } }
                """,
            _ => "public class OrdinaryLibrary { }",
        });
        var result = await fixture.BuildAsync(project);
        result.Passed();
        var (index, _) = ReadArchive(PackageOutput(result).Path);
        Assert.Equal(scenario == "unversioned" ? ["Simple"] : [], index.GetProperty("resources").EnumerateObject().Select(value => value.Name));
        Assert.Equal(scenario == "configuration", index.GetProperty("settings").TryGetProperty("configurationType", out _));
    }

    [Fact]
    public async Task ResourceChanges_ReplaceOldRegistrationsAndAllowAnEmptyExtension()
    {
        var project = await fixture.CreateRootAsync("net10.0");
        (await fixture.BuildAsync(project)).Passed();
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(project)!, "Model.cs"), "public class OrdinaryLibrary { }");
        var result = await fixture.BuildAsync(project);
        result.Passed();
        Assert.Equal(1, result.Count("Csc"));
        Assert.True(PackageOutput(result).Changed);
        var (index, _) = ReadArchive(PackageOutput(result).Path);
        Assert.Empty(index.GetProperty("resources").EnumerateObject());
        Assert.False(index.GetProperty("settings").TryGetProperty("configurationType", out _));
        var source = """
            using Azure.Deployments.Extensibility.TypeGeneration.Attributes;
            [ResourceType("Added", "v1")] public class Added { public bool Value { get; set; } }
            """;
        var model = Path.Combine(Path.GetDirectoryName(project)!, "Model.cs");
        foreach (var kind in new[] { "BooleanType", "StringType" })
        {
            File.WriteAllText(model, kind == "BooleanType" ? source : source.Replace("bool", "string?"));
            var changed = await fixture.BuildAsync(project);
            changed.Passed();
            Assert.Equal(1, changed.Count("Csc"));
            Assert.True(PackageOutput(changed).Changed);
            var (newIndex, types) = ReadArchive(PackageOutput(changed).Path);
            Assert.Equal("Added@v1", Assert.Single(newIndex.GetProperty("resources").EnumerateObject()).Name);
            var resource = Resolve(newIndex.GetProperty("resources").GetProperty("Added@v1"), types, crossFile: true);
            var value = Resolve(resource.GetProperty("body"), types).GetProperty("properties").GetProperty("value").GetProperty("type");
            if (kind == "BooleanType") { Assert.Equal(kind, Resolve(value, types).GetProperty("$type").GetString()); }
            else { AssertNullable(value, types); }
        }
    }

    [Theory]
    [InlineData("GetBicepTypeGenerationLocalContributionArtifact")]
    [InlineData("GenerateBicepTypeGenerationPackage")]
    public async Task FreshQueries_CannotReuseOldBuildCompletion(string target)
    {
        var project = await fixture.CreateRootAsync("net10.0");
        var first = await fixture.BuildAsync(project);
        first.Passed();
        var package = PackageOutput(first).Path;
        var paths = new[] { package, Carrier(project, "net10.0"), State(project, "net10.0", "producer-context.json") };
        var before = Snapshot(paths);
        var query = await fixture.BuildAsync(project, target);
        Assert.NotEqual(0, query.ExitCode);
        Assert.Contains("No current normal Build completion", query.Log);
        Assert.Equal(0, query.Count("Csc"));
        Assert.Equal(0, query.Count("BicepTypeGenerationVerifyContribution"));
        Assert.Equal(0, query.Count("BicepTypeGenerationCompleteProjectBuild"));
        Assert.DoesNotContain("TGTEST_PACKAGE|", query.Log);
        AssertSnapshot(before, paths);
        var current = await fixture.BuildAsync(project, "Build;GetBicepTypeGenerationLocalContributionArtifact");
        current.Passed();
        Assert.Equal(0, current.Count("Csc"));
        Assert.Equal(1, current.Count("BicepTypeGenerationVerifyContribution"));
        Assert.Equal(1, current.Count("BicepTypeGenerationValidateLocalArtifact"));
        AssertSnapshot(before, paths);
    }

    [Fact]
    public async Task ProducerOnlyBuild_CanBeQueriedInTheSameSessionWithoutRootGeneration()
    {
        var project = await fixture.CreateAsync("net10.0");
        var result = await fixture.BuildAsync(project, "Build;GetBicepTypeGenerationLocalContributionArtifact");
        result.Passed();
        Assert.Equal(1, result.Count("Csc"));
        Assert.Equal(1, result.Count("BicepTypeGenerationVerifyContribution"));
        Assert.Equal(1, result.Count("BicepTypeGenerationValidateLocalArtifact"));
        Assert.Equal(0, result.Count("BicepTypeGenerationGeneratePackage"));
        Assert.False(File.Exists(State(project, "net10.0", "types.tgz")));
    }

    [Theory]
    [InlineData("carrier")]
    [InlineData("assembly")]
    [InlineData("pending")]
    public async Task ChangesAfterLocalVerification_AreRejectedByTheRoot(string artifact)
    {
        var project = await fixture.CreateRootAsync("net10.0");
        var first = await fixture.BuildAsync(project);
        first.Passed();
        var package = PackageOutput(first).Path;
        var before = Snapshot([package]);
        var path = artifact switch
        {
            "carrier" => Carrier(project, "net10.0"),
            "assembly" => Path.Combine(Intermediate(project, "net10.0"), "Consumer.dll"),
            _ => State(project, "net10.0", "compilation.pending"),
        };
        var hooks = Path.Combine(Path.GetDirectoryName(project)!, "Hooks.targets");
        var document = XDocument.Load(hooks);
        document.Root!.Add(new XElement("Target", new XAttribute("Name", "MutateAfterVerificationForTest"),
            new XAttribute("BeforeTargets", "GenerateBicepTypeGenerationPackage"),
            new XElement("WriteLinesToFile", new XAttribute("File", path), new XAttribute("Overwrite", "true"),
                new XAttribute("Lines", "TEST: artifact changed after local verification."))));
        document.Save(hooks);
        var failed = await fixture.BuildAsync(project);
        Assert.NotEqual(0, failed.ExitCode);
        Assert.Equal(1, failed.Count("BicepTypeGenerationVerifyContribution"));
        Assert.Equal(1, failed.Count("BicepTypeGenerationGeneratePackage"));
        Assert.Contains(artifact == "carrier" ? "TG3001" : "TG3102", failed.Log);
        Assert.DoesNotContain("TGTEST_PACKAGE|", failed.Log);
        AssertSnapshot(before, [package]);
        Assert.Equal("TEST: artifact changed after local verification.", File.ReadAllText(path).Trim());
    }

    [Theory]
    [InlineData("csharp", "CS1002")]
    [InlineData("resource", "TG1201")]
    [InlineData("configuration", "TG1503")]
    [InlineData("multiple-configurations", "TG1205")]
    public async Task InvalidSource_PreservesTheOldPackageWithoutReturningIt(string scenario, string code)
    {
        var project = await fixture.CreateRootAsync("net10.0");
        var first = await fixture.BuildAsync(project);
        first.Passed();
        var package = PackageOutput(first).Path;
        var before = Snapshot([package]);
        var directory = Path.GetDirectoryName(project)!;
        File.WriteAllText(Path.Combine(directory, "Other.cs"), scenario switch
        {
            "csharp" => "public class Other { public int Value => 1 }",
            "resource" => """
                using Azure.Deployments.Extensibility.TypeGeneration.Attributes;
                [ResourceType("")] public class BadResource { }
                """,
            _ => "public class Other { }",
        });
        if (scenario is "configuration" or "multiple-configurations")
        {
            File.WriteAllText(Path.Combine(directory, "Model.cs"), scenario == "configuration" ? """
                using Azure.Deployments.Extensibility.TypeGeneration.Attributes;
                [BicepConfiguration] public class BadConfiguration
                {
                    public System.Collections.Generic.Dictionary<int, string>? Values { get; set; }
                }
                """ : """
                using Azure.Deployments.Extensibility.TypeGeneration.Attributes;
                [BicepConfiguration] public class FirstConfiguration { }
                [BicepConfiguration] public class SecondConfiguration { }
                """);
        }
        var failed = await fixture.BuildAsync(project);
        Assert.NotEqual(0, failed.ExitCode);
        Assert.Contains(code, failed.Log);
        Assert.DoesNotContain("TGTEST_PACKAGE|", failed.Log);
        AssertSnapshot(before, [package]);
        Assert.Equal(scenario is "configuration" or "multiple-configurations" ? 1 : 0, failed.Count("BicepTypeGenerationGeneratePackage"));
    }

    [Fact]
    public async Task DeferredWarningsTreatedAsErrors_StopBeforePublication()
    {
        var project = await fixture.CreateRootAsync("net10.0");
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(project)!, "Model.cs"), """
            #nullable disable
            using Azure.Deployments.Extensibility.TypeGeneration.Attributes;
            [BicepConfiguration] public class Configuration { public string Organization { get; set; } }
            """);
        var first = await fixture.BuildAsync(project);
        first.Passed();
        Assert.Contains("warning TG1505", first.Log);
        var package = PackageOutput(first).Path;
        var before = Snapshot([package]);
        var failed = await fixture.BuildAsync(project, "Build", "-warnaserror:TG1505");
        Assert.NotEqual(0, failed.ExitCode);
        Assert.Equal(0, failed.Count("Csc"));
        Assert.Contains("error TG1505", failed.Log);
        Assert.DoesNotContain("TGTEST_PACKAGE|", failed.Log);
        AssertSnapshot(before, [package]);
    }

    [Theory]
    [InlineData("BicepExtensionName", "", "TG1001")]
    [InlineData("BicepExtensionVersion", "", "TG1002")]
    [InlineData("BicepExtensionIsSingleton", "not-a-boolean", "TG3101")]
    public async Task InvalidRootMetadata_PreservesTheOwnedPackageAndReceipt(string property, string value, string code)
    {
        var project = await fixture.CreateRootAsync("net10.0");
        var package = Path.Combine(fixture.Root, Guid.NewGuid().ToString("N"), "types.tgz");
        Settings(project, "BicepTypeGenerationOutputPath", package);
        (await fixture.BuildAsync(project)).Passed();
        var receipt = State(project, "net10.0", "package-ownership.json");
        var before = Snapshot([package, receipt]);
        Settings(project, property, value);
        var failed = await fixture.BuildAsync(project);
        Assert.NotEqual(0, failed.ExitCode);
        Assert.Contains(code, failed.Log);
        Assert.Equal(1, failed.Count("BicepTypeGenerationGeneratePackage"));
        Assert.DoesNotContain("TGTEST_PACKAGE|", failed.Log);
        AssertSnapshot(before, [package, receipt]);
        AssertOutsideFileWrites(failed, project, "net10.0", package);
    }

    [Theory]
    [InlineData("external")]
    [InlineData("intermediate")]
    [InlineData("in-project")]
    public async Task NonDefaultOutput_IsReusedOnlyWithMatchingOwnership(string location)
    {
        var project = await fixture.CreateRootAsync("net10.0");
        var package = location switch
        {
            "intermediate" => Path.Combine(Intermediate(project, "net10.0"), "custom.tgz"),
            "in-project" => Path.Combine(Path.GetDirectoryName(project)!, "artifacts", "types.tgz"),
            _ => Path.Combine(fixture.Root, Guid.NewGuid().ToString("N"), "types.tgz"),
        };
        Settings(project, "BicepTypeGenerationOutputPath", package);
        var first = await fixture.BuildAsync(project);
        first.Passed();
        Assert.Equal(package, PackageOutput(first).Path);
        var receipt = State(project, "net10.0", "package-ownership.json");
        var before = Snapshot([package, receipt]);
        var repeated = await fixture.BuildAsync(project);
        repeated.Passed();
        Assert.Equal(0, repeated.Count("Csc"));
        Assert.False(PackageOutput(repeated).Changed);
        AssertSnapshot(before, [package, receipt]);
        AssertOutsideFileWrites(repeated, project, "net10.0", package);
        File.AppendAllText(package, "foreign modification");
        var changed = Snapshot([package, receipt]);
        var failed = await fixture.BuildAsync(project);
        Assert.NotEqual(0, failed.ExitCode);
        Assert.Contains("TG3202", failed.Log);
        Assert.DoesNotContain("TGTEST_PACKAGE|", failed.Log);
        AssertSnapshot(changed, [package, receipt]);
    }

    [Fact]
    public async Task DefaultCleanAndRebuild_RemoveAndRecreateOnlyOwnedOutputs()
    {
        var project = await fixture.CreateRootAsync("net10.0");
        var first = await fixture.BuildAsync(project);
        first.Passed();
        var package = PackageOutput(first).Path;
        var bytes = File.ReadAllBytes(package);
        var unrelated = Path.Combine(Path.GetDirectoryName(project)!, "author.txt");
        File.WriteAllText(unrelated, "keep");
        (await fixture.BuildAsync(project, "Clean")).Passed();
        Assert.False(File.Exists(package));
        Assert.False(File.Exists(Carrier(project, "net10.0")));
        Assert.False(File.Exists(State(project, "net10.0", "producer-context.json")));
        var rebuilt = await fixture.BuildAsync(project, "Rebuild");
        rebuilt.Passed();
        Assert.Equal(1, rebuilt.Count("Csc"));
        Assert.True(PackageOutput(rebuilt).Changed);
        Assert.Equal(bytes, File.ReadAllBytes(package));
        Assert.Equal("keep", File.ReadAllText(unrelated));
        AssertOutsideFileWrites(rebuilt, project, "net10.0", package);
    }

    [Theory]
    [InlineData("None")]
    [InlineData("NoneUpdate")]
    [InlineData("Content")]
    [InlineData("Compile")]
    public async Task InProjectOutput_DoesNotHideExplicitInputs(string itemType)
    {
        var project = await fixture.CreateRootAsync("net10.0");
        var package = Path.Combine(Path.GetDirectoryName(project)!, "artifacts", "types.tgz");
        Settings(project, "BicepTypeGenerationOutputPath", package);
        (await fixture.BuildAsync(project)).Passed();
        var before = Snapshot([package, State(project, "net10.0", "package-ownership.json")]);
        var document = XDocument.Load(project);
        document.Root!.Add(itemType == "NoneUpdate"
            ? new XElement("ItemGroup", new XElement("None", new XAttribute("Update", package),
                new XElement("CopyToOutputDirectory", "Never")))
            : new XElement("ItemGroup",
                new XElement("None", new XAttribute("Remove", package)),
                new XElement(itemType, new XAttribute("Include", package))));
        document.Save(project);
        var failed = await fixture.BuildAsync(project);
        Assert.NotEqual(0, failed.ExitCode);
        Assert.Contains("TG3101", failed.Log);
        Assert.Contains("overlaps an input or reserved output", failed.Log);
        Assert.Equal(0, failed.Count("Csc"));
        Assert.DoesNotContain("TGTEST_PACKAGE|", failed.Log);
        AssertSnapshot(before, [package, State(project, "net10.0", "package-ownership.json")]);
    }

    [Fact]
    public async Task ImplicitNone_IsNotProofOfOwnershipForAnExistingFile()
    {
        var project = await fixture.CreateRootAsync("net10.0");
        var package = Path.Combine(Path.GetDirectoryName(project)!, "author.tgz");
        File.WriteAllText(package, "author-owned file");
        var before = Snapshot([package]);
        Settings(project, "BicepTypeGenerationOutputPath", package);
        var failed = await fixture.BuildAsync(project);
        Assert.NotEqual(0, failed.ExitCode);
        Assert.Contains("TG3202", failed.Log);
        Assert.DoesNotContain("TGTEST_PACKAGE|", failed.Log);
        AssertSnapshot(before, [package]);
    }

    [Fact]
    public async Task RootOnly_DoesNotRequireAPlainDependencyToInstallTheBuildPackage()
    {
        var project = await fixture.CreateRootAsync("net10.0");
        var directory = Path.Combine(fixture.Root, "plain " + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var dependency = Path.Combine(directory, "Plain.csproj");
        File.WriteAllText(dependency, "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>");
        File.WriteAllText(Path.Combine(directory, "Plain.cs"), "public class Plain { }");
        var document = XDocument.Load(project);
        document.Root!.Add(new XElement("ItemGroup", new XElement("ProjectReference", new XAttribute("Include", dependency))));
        document.Save(project);
        await fixture.RestoreAsync(project);
        var result = await fixture.BuildAsync(project);
        result.Passed();
        AssertPackage(PackageOutput(result).Path);
        Assert.Equal(2, result.Count("Csc"));
        Assert.Equal(1, result.Count("BicepTypeGenerationVerifyContribution"));
        Assert.Equal(1, result.Count("BicepTypeGenerationValidateLocalArtifact"));
        Assert.False(result.Targets.ContainsKey("GetBicepTypeGenerationContributionArtifacts"));
        Assert.Empty(Directory.GetFiles(directory, "*ContributionManifest*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task InterruptedPreparation_PreservesPackageAndRecoversOnTheNextNormalBuild()
    {
        var project = await fixture.CreateRootAsync("net10.0");
        var first = await fixture.BuildAsync(project);
        first.Passed();
        var package = PackageOutput(first).Path;
        var before = Snapshot([package]);
        var hooks = Path.Combine(Path.GetDirectoryName(project)!, "Hooks.targets");
        var document = XDocument.Load(hooks);
        document.Root!.Add(new XElement("Target", new XAttribute("Name", "InterruptForTest"),
            new XAttribute("AfterTargets", "PrepareBicepTypeGenerationCompilation"),
            new XElement("Error", new XAttribute("Text", "TEST: interrupted after pending marker."))));
        document.Save(hooks);
        var failed = await fixture.BuildAsync(project);
        Assert.NotEqual(0, failed.ExitCode);
        Assert.Contains("TEST: interrupted after pending marker.", failed.Log);
        Assert.True(File.Exists(State(project, "net10.0", "compilation.pending")));
        Assert.DoesNotContain("TGTEST_PACKAGE|", failed.Log);
        AssertSnapshot(before, [package]);
        document.Root.Elements("Target").Single(value => (string?)value.Attribute("Name") == "InterruptForTest").Remove();
        document.Save(hooks);
        var recovered = await fixture.BuildAsync(project);
        recovered.Passed();
        Assert.Equal(1, recovered.Count("Csc"));
        Assert.False(File.Exists(State(project, "net10.0", "compilation.pending")));
        Assert.False(PackageOutput(recovered).Changed);
        AssertSnapshot(before, [package]);
    }

    private static void Settings(string project, string name, string value)
    {
        var path = Path.Combine(Path.GetDirectoryName(project)!, "Settings.props");
        var document = XDocument.Load(path);
        document.Root!.Element("PropertyGroup")!.SetElementValue(name, value);
        document.Save(path);
    }

    private static (string Path, bool Changed, string ProjectPath, string TargetFramework) PackageOutput(PackageBuildResult result)
    {
        var line = Assert.Single(result.Log.Split('\n').Select(value => value.Trim()), value => value.StartsWith("TGTEST_PACKAGE|", StringComparison.Ordinal));
        var parts = line.Split('|');
        Assert.Equal(5, parts.Length);
        Assert.True(Path.IsPathFullyQualified(parts[1]));
        return (parts[1], bool.Parse(parts[2]), parts[3], parts[4]);
    }

    private static void AssertPackage(string path)
    {
        var (index, types) = ReadArchive(path);
        var settings = index.GetProperty("settings");
        Assert.Equal("Contoso", settings.GetProperty("name").GetString());
        Assert.Equal("1.2", settings.GetProperty("version").GetString());
        Assert.False(settings.GetProperty("isSingleton").GetBoolean());
        Assert.Equal(["Repository@2026-08-01", "Repository@2026-09-01"], index.GetProperty("resources").EnumerateObject().Select(value => value.Name));
        foreach (var resource in index.GetProperty("resources").EnumerateObject())
        {
            var definition = Resolve(resource.Value, types, crossFile: true);
            Assert.Equal(31, definition.GetProperty("readableScopes").GetInt32());
            Assert.Equal(31, definition.GetProperty("writableScopes").GetInt32());
            var properties = Resolve(definition.GetProperty("body"), types).GetProperty("properties");
            Assert.Equal(["description", "name", "url"], properties.EnumerateObject().Select(value => value.Name).Order(StringComparer.Ordinal));
            Assert.Equal(17, properties.GetProperty("name").GetProperty("flags").GetInt32());
            Assert.Equal("Repository name", properties.GetProperty("name").GetProperty("description").GetString());
            Assert.Equal("StringType", Resolve(properties.GetProperty("name").GetProperty("type"), types).GetProperty("$type").GetString());
            Assert.Equal(2, properties.GetProperty("url").GetProperty("flags").GetInt32());
            foreach (var property in new[] { "description", "url" }) { AssertNullable(properties.GetProperty(property).GetProperty("type"), types); }
        }
        var configuration = Resolve(settings.GetProperty("configurationType"), types, crossFile: true);
        AssertNullable(configuration.GetProperty("properties").GetProperty("organization").GetProperty("type"), types);
    }

    private static void AssertNullable(JsonElement reference, JsonElement types)
    {
        var union = Resolve(reference, types);
        Assert.Equal("UnionType", union.GetProperty("$type").GetString());
        Assert.Equal(["NullType", "StringType"], union.GetProperty("elements").EnumerateArray()
            .Select(value => Resolve(value, types).GetProperty("$type").GetString()).Order(StringComparer.Ordinal));
    }

    private static void AssertOutsideFileWrites(PackageBuildResult result, string project, string framework, string package)
    {
        var receipt = State(project, framework, "package-ownership.json");
        foreach (var line in result.Log.Split('\n').Select(value => value.Trim()).Where(value =>
            value.StartsWith("TGTEST_BEFORE_ROOT_WRITES|", StringComparison.Ordinal) ||
            value.StartsWith("TGTEST_AFTER_ROOT_WRITES|", StringComparison.Ordinal) ||
            value.StartsWith("TGTEST_INPUTS|", StringComparison.Ordinal) ||
            value.StartsWith("TGTEST_OUTPUTS|", StringComparison.Ordinal)))
        {
            Assert.DoesNotContain(package, line.Split('|'));
            Assert.DoesNotContain(receipt, line.Split('|'));
        }
        var persisted = File.ReadAllLines(Path.Combine(Intermediate(project, framework), "Consumer.csproj.FileListAbsolute.txt"));
        Assert.DoesNotContain(package, persisted);
        Assert.DoesNotContain(receipt, persisted);
    }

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
}
