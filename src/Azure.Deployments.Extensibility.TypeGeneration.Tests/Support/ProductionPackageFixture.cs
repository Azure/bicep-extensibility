// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.IO.Compression;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using System.Xml.Linq;
using Xunit;

namespace Azure.Deployments.Extensibility.TypeGeneration.Tests.Support;

public sealed class ProductionPackageFixture : IAsyncLifetime
{
    private readonly bool retain = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("BICEP_TYPEGEN_TEST_ARTIFACTS"));
    private int invocation;
    private string? upgradedVersion;
    internal string Root { get; } = Path.Combine(Environment.GetEnvironmentVariable("BICEP_TYPEGEN_TEST_ARTIFACTS") ??
        Path.Combine(Path.GetTempPath(), "TypeGenerationPackageTests"), Guid.NewGuid().ToString("N"));
    internal string Version { get; private set; } = "";
    internal string Configuration => typeof(ProductionPackageFixture).Assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()!.Configuration;
    internal string Cache => Path.Combine(Root, "packages");
    internal string Feed => Path.Combine(Root, "feed");
    internal string Inspector => Path.Combine(RealProjectFixture.RepositoryRoot, "src", "Azure.Deployments.Extensibility.TypeGeneration.Tests",
        "Fixtures", "BuildPackage", "BuildLogInspector", "bin", Configuration, "net10.0", "BuildLogInspector.dll");

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(Root);
        foreach (var name in new[] { "Sdk", "Build" })
        {
            var project = Path.Combine(RealProjectFixture.RepositoryRoot, "src", $"Azure.Deployments.Extensibility.TypeGeneration.{name}",
                $"Azure.Deployments.Extensibility.TypeGeneration.{name}.csproj");
            var result = await RealProjectFixture.RunProcessAsync(RealProjectFixture.RepositoryRoot,
                ["pack", project, "--configuration", Configuration, "--no-restore", "--output", Feed, "--nologo", "-nr:false"]);
            File.WriteAllText(Path.Combine(Root, $"Pack_{name}.log"), result.Output + result.Error);
            Assert.True(result.ExitCode == 0, result.Output + result.Error);
        }
        var package = Directory.GetFiles(Feed, "Bicep.TypeGeneration.Build.*.nupkg").Single();
        using (var zip = ZipFile.OpenRead(package))
        {
            using var nuspec = zip.Entries.Single(entry => entry.FullName.EndsWith(".nuspec", StringComparison.Ordinal)).Open();
            Version = XDocument.Load(nuspec).Descendants().Single(element => element.Name.LocalName == "version").Value;
            foreach (var required in new[]
            {
                "build/Bicep.TypeGeneration.Build.props", "build/Bicep.TypeGeneration.Build.targets",
                "buildMultiTargeting/Bicep.TypeGeneration.Build.props", "buildMultiTargeting/Bicep.TypeGeneration.Build.targets",
                "integration/Bicep.TypeGeneration.Release.props", "integration/Bicep.TypeGeneration.Tasks.targets",
                "analyzers/dotnet/cs/Bicep.TypeGeneration.Generator.dll", "tasks/core/Bicep.TypeGeneration.MSBuild.dll",
            })
            {
                Assert.NotNull(zip.GetEntry(required));
            }
            Assert.DoesNotContain(zip.Entries, entry => entry.FullName.StartsWith("lib/", StringComparison.Ordinal) ||
                entry.FullName.StartsWith("ref/", StringComparison.Ordinal) || entry.FullName.StartsWith("runtimes/", StringComparison.Ordinal) ||
                entry.FullName.StartsWith("buildTransitive/", StringComparison.Ordinal) ||
                Path.GetFileName(entry.FullName).StartsWith("Microsoft.CodeAnalysis", StringComparison.Ordinal) ||
                Path.GetFileName(entry.FullName).StartsWith("Microsoft.Build", StringComparison.Ordinal));
            foreach (var entry in zip.Entries.Where(entry => entry.FullName.EndsWith("/Bicep.TypeGeneration.Generator.dll", StringComparison.Ordinal) ||
                entry.FullName.EndsWith("/Bicep.TypeGeneration.MSBuild.dll", StringComparison.Ordinal)))
            {
                using var input = entry.Open();
                using var memory = new MemoryStream();
                input.CopyTo(memory);
                memory.Position = 0;
                using var pe = new PEReader(memory);
                var metadata = pe.GetMetadataReader();
                var release = metadata.TypeDefinitions.Select(metadata.GetTypeDefinition)
                    .Single(type => metadata.GetString(type.Namespace) == "Bicep.TypeGeneration" && metadata.GetString(type.Name) == "ReleaseInformation");
                var field = release.GetFields().Select(metadata.GetFieldDefinition).Single(value => metadata.GetString(value.Name) == "Version");
                Assert.Equal(Version, System.Text.Encoding.Unicode.GetString(metadata.GetBlobBytes(metadata.GetConstant(field.GetDefaultValue()).Value)));
            }
        }
        var dependencyCache = Environment.GetEnvironmentVariable("NUGET_PACKAGES") ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
        new XDocument(new XElement("configuration",
            new XElement("packageSources", new XElement("clear"),
                new XElement("add", new XAttribute("key", "TestFeed"), new XAttribute("value", Feed)),
                new XElement("add", new XAttribute("key", "Dependencies"), new XAttribute("value", dependencyCache))),
            new XElement("packageSourceMapping",
                new XElement("packageSource", new XAttribute("key", "TestFeed"),
                    new XElement("package", new XAttribute("pattern", "Bicep.TypeGeneration.Build")),
                    new XElement("package", new XAttribute("pattern", "Azure.Deployments.Extensibility.TypeGeneration.Sdk"))),
                new XElement("packageSource", new XAttribute("key", "Dependencies"), new XElement("package", new XAttribute("pattern", "*"))))))
            .Save(Path.Combine(Root, "NuGet.Config"));
        File.Copy(Path.Combine(RealProjectFixture.RepositoryRoot, "global.json"), Path.Combine(Root, "global.json"));
        File.WriteAllText(Path.Combine(Root, "Directory.Build.props"), "<Project />");
        File.WriteAllText(Path.Combine(Root, "Directory.Build.targets"), "<Project />");
    }

    internal async Task<string> CreateAsync(string framework, bool authoring = true, string extraProperties = "")
    {
        var directory = Path.Combine(Root, "consumer space " + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var project = Path.Combine(directory, "Consumer.csproj");
        new XDocument(new XElement("Project", new XAttribute("Sdk", "Microsoft.NET.Sdk"),
            new XElement("PropertyGroup",
                new XElement(framework.Contains(';') ? "TargetFrameworks" : "TargetFramework", framework),
                new XElement("LangVersion", "12.0"), new XElement("Nullable", "enable"),
                new XElement("NuGetAudit", "false"), new XElement("UseSharedCompilation", "false"),
                new XElement("ProduceReferenceAssembly", "true")),
            new XElement("Import", new XAttribute("Project", "Settings.props")),
            new XElement("ItemGroup",
                new XElement("PackageReference", new XAttribute("Include", "Bicep.TypeGeneration.Build"),
                    new XAttribute("Version", Version), new XAttribute("PrivateAssets", "all")),
                authoring ? new XElement("PackageReference", new XAttribute("Include", "Azure.Deployments.Extensibility.TypeGeneration.Sdk"),
                    new XAttribute("Version", Version)) : null),
            new XElement("Import", new XAttribute("Project", "Hooks.targets")))).Save(project);
        File.WriteAllText(Path.Combine(directory, "Settings.props"), "<Project><PropertyGroup>" + extraProperties + "</PropertyGroup></Project>");
        File.WriteAllText(Path.Combine(directory, "Hooks.targets"), """
            <Project>
              <Target Name="ObserveProducerForTest" AfterTargets="Build" DependsOnTargets="CompleteBicepTypeGenerationProjectBuild"
                      Condition="'$(IsCrossTargetingBuild)' != 'true' And '$(DesignTimeBuild)' != 'true'">
                <Error Condition="'@(_BicepTypeGenerationRecordedLocalArtifact)' == ''" Text="TEST: no current descriptor." />
                <Message Importance="high" Text="TGTEST_DESCRIPTOR|@(_BicepTypeGenerationRecordedLocalArtifact->'%(TargetFramework)|%(Identity)|%(CarrierPath)|%(ManifestContentHash)|%(AssemblyMvid)|%(ProjectPath)|%(ProducerVersion)|%(BuildVariantKey)')" />
                <Message Importance="high" Text="TGTEST_WRITES|@(FileWrites, '|')" />
                <Message Importance="high" Text="TGTEST_INPUTS|@(CustomAdditionalCompileInputs, '|')" />
                <Message Importance="high" Text="TGTEST_OUTPUTS|@(CustomAdditionalCompileOutputs, '|')" />
              </Target>
            </Project>
            """);
        File.WriteAllText(Path.Combine(directory, "Model.cs"), authoring ? """
            using Azure.Deployments.Extensibility.TypeGeneration.Attributes;
            [ResourceType("Sample", "v1")]
            public class Sample
            {
                [TypeProperty("A description with quotes, */ and \u00e9.")]
                public string Value { get; set; } = "";
            }
            """ : "public class OrdinaryLibrary { }");
        File.WriteAllText(Path.Combine(directory, "Other.cs"), "public static class Other { public static int Value() => 1; }");
        await RestoreAsync(project);
        return project;
    }

    internal async Task RestoreAsync(string project)
    {
        var restore = await InvokeAsync(project, ["restore", project, "--packages", Cache, "--configfile", Path.Combine(Root, "NuGet.Config"), "--nologo"]);
        Assert.True(restore.ExitCode == 0, restore.Output + restore.Error);
    }

    internal async Task<string> UpgradeVersionAsync()
    {
        if (upgradedVersion is not null) { return upgradedVersion; }
        var project = Path.Combine(RealProjectFixture.RepositoryRoot, "src", "Azure.Deployments.Extensibility.TypeGeneration.Build",
            "Azure.Deployments.Extensibility.TypeGeneration.Build.csproj");
        var result = await RealProjectFixture.RunProcessAsync(RealProjectFixture.RepositoryRoot,
            ["pack", project, "--configuration", Configuration, "--no-restore", "--output", Feed, "-p:OverrideBuildNumberOffset=1000", "--nologo", "-nr:false"]);
        File.WriteAllText(Path.Combine(Root, "Pack_Upgrade.log"), result.Output + result.Error);
        Assert.True(result.ExitCode == 0, result.Output + result.Error);
        var package = Directory.GetFiles(Feed, "Bicep.TypeGeneration.Build.*.nupkg").Single(path =>
            !Path.GetFileName(path).Equals($"Bicep.TypeGeneration.Build.{Version}.nupkg", StringComparison.OrdinalIgnoreCase));
        using var zip = ZipFile.OpenRead(package);
        using var stream = zip.Entries.Single(entry => entry.FullName.EndsWith(".nuspec", StringComparison.Ordinal)).Open();
        upgradedVersion = XDocument.Load(stream).Descendants().Single(element => element.Name.LocalName == "version").Value;
        Assert.NotEqual(Version, upgradedVersion);
        return upgradedVersion;
    }

    internal async Task<PackageBuildResult> BuildAsync(string project, string target = "Build", params string[] properties)
    {
        var binlog = Path.Combine(Root, $"Build_{Interlocked.Increment(ref invocation):D4}.binlog");
        var result = await InvokeAsync(project,
            ["msbuild", project, "-t:" + target, "-p:Configuration=Release", "-nologo", "-m:2", "-nr:false", "-v:minimal", "-bl:" + binlog, .. properties]);
        var inspected = await RealProjectFixture.RunProcessAsync(RealProjectFixture.RepositoryRoot, [Inspector, binlog]);
        Assert.True(inspected.ExitCode == 0, inspected.Error + inspected.Output);
        using var counts = JsonDocument.Parse(inspected.Output);
        var tasks = counts.RootElement.GetProperty("Tasks").EnumerateObject().ToDictionary(value => value.Name, value => value.Value.GetInt32(), StringComparer.Ordinal);
        var targets = counts.RootElement.GetProperty("Targets").EnumerateObject().ToDictionary(value => value.Name, value => value.Value.GetInt32(), StringComparer.Ordinal);
        File.WriteAllText(Path.ChangeExtension(binlog, ".counts.json"), inspected.Output);
        return new(result.ExitCode, result.Output + result.Error, tasks, targets, binlog);
    }

    private async Task<ProcessResult> InvokeAsync(string project, string[] args)
    {
        var id = Interlocked.Increment(ref invocation);
        File.WriteAllText(Path.Combine(Root, $"Command_{id:D4}.json"), JsonSerializer.Serialize(new { Project = project, Arguments = args, PackageCache = Cache }));
        var result = await RealProjectFixture.RunProcessAsync(Path.GetDirectoryName(project)!, args,
            new Dictionary<string, string> { ["NUGET_PACKAGES"] = Cache });
        File.WriteAllText(Path.Combine(Root, $"Command_{id:D4}.log"), result.Output + result.Error);
        return result;
    }

    internal static string Intermediate(string project, string framework) => Path.Combine(Path.GetDirectoryName(project)!, "obj", "Release", framework);
    internal static string Carrier(string project, string framework) => Path.Combine(Intermediate(project, framework), "generated",
        "Bicep.TypeGeneration.Generator", "Bicep.TypeGeneration.Generator.ContributionGenerator", "Bicep.TypeGeneration.ContributionManifest.g.cs");
    internal static string State(string project, string framework, string file) => Path.Combine(Intermediate(project, framework), "bicep-type-generation", file);

    public Task DisposeAsync()
    {
        if (!retain && Directory.Exists(Root)) { Directory.Delete(Root, recursive: true); }
        return Task.CompletedTask;
    }
}

internal sealed record PackageBuildResult(int ExitCode, string Log, IReadOnlyDictionary<string, int> Tasks,
    IReadOnlyDictionary<string, int> Targets, string Binlog)
{
    public int Count(string name) => Tasks.GetValueOrDefault(name);
    public void Passed() => Assert.True(ExitCode == 0, Log);
}
