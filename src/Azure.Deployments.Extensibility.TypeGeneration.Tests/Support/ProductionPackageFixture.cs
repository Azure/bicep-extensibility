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
    private static readonly SemaphoreSlim PackageBuildLock = new(1, 1);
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
            await PackAsync(name, $"Pack_{name}.log");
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
        var project = CreateProject(directory, "Consumer", framework, authoring, extraProperties);
        await RestoreAsync(project);
        return project;
    }

    internal string CreateProject(string directory, string name, string framework, bool authoring = true, string extraProperties = "")
    {
        Directory.CreateDirectory(directory);
        var project = Path.Combine(directory, name + ".csproj");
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
                <Message Importance="high" Text="TGTEST_DESCRIPTOR|@(_BicepTypeGenerationRecordedLocalArtifact->'%(TargetFramework)|%(Identity)|%(CarrierPath)|%(ManifestContentHash)|%(AssemblyMvid)|%(ProjectPath)|%(ProducerVersion)|%(BuildVariantKey)|%(Configuration)|%(Platform)|%(RuntimeIdentifier)|%(ProtocolVersion)|%(AssemblyName)|%(AssemblyIdentity)|%(ImplementationAssemblyPath)|%(ProducerContextPath)|%(PendingMarkerPath)')" />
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
        return project;
    }

    internal async Task RestoreAsync(string project, params string[] properties)
    {
        var restore = await InvokeAsync(project, ["restore", project, "--packages", Cache, "--configfile", Path.Combine(Root, "NuGet.Config"), "--nologo", "-nr:false", .. properties]);
        Assert.True(restore.ExitCode == 0, restore.Output + restore.Error);
    }

    internal async Task<string> CreateRootAsync(string framework, bool authoring = true, string extraProperties = "")
    {
        var project = await CreateAsync(framework, authoring,
            "<BicepTypeGenerationEnabled>true</BicepTypeGenerationEnabled><BicepExtensionName>Contoso</BicepExtensionName>" +
            "<BicepExtensionVersion>1.2</BicepExtensionVersion><BicepExtensionIsSingleton>false</BicepExtensionIsSingleton>" + extraProperties);
        if (authoring)
        {
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(project)!, "CompilerCompatibility.cs"), """
                #if NETSTANDARD2_0
                namespace System.Runtime.CompilerServices
                {
                    [System.AttributeUsage(System.AttributeTargets.Class | System.AttributeTargets.Struct | System.AttributeTargets.Field | System.AttributeTargets.Property, Inherited = false)]
                    internal sealed class RequiredMemberAttribute : System.Attribute { }
                    [System.AttributeUsage(System.AttributeTargets.All, AllowMultiple = true, Inherited = false)]
                    internal sealed class CompilerFeatureRequiredAttribute : System.Attribute
                    {
                        public CompilerFeatureRequiredAttribute(string name) { FeatureName = name; }
                        public string FeatureName { get; }
                        public bool IsOptional { get; set; }
                    }
                }
                #endif
                """);
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(project)!, "Model.cs"), """
                using Azure.Bicep.Types.Concrete;
                using Azure.Deployments.Extensibility.TypeGeneration.Attributes;
                public class RepositoryIdentifiers
                {
                    [TypeProperty("Repository name", ObjectTypePropertyFlags.Identifier | ObjectTypePropertyFlags.Required)]
                    public required string Name { get; set; }
                }
                [ResourceType("Repository", ApiVersions = new[] { "2026-08-01", "2026-09-01" })]
                public sealed class Repository : RepositoryIdentifiers
                {
                    [TypeProperty("Repository description")]
                    public string? Description { get; set; }
                    [TypeProperty("Repository URL", ObjectTypePropertyFlags.ReadOnly)]
                    public string? Url { get; set; }
                }
                [BicepConfiguration]
                public sealed class ContosoConfiguration
                {
                    [TypeProperty("Organization")]
                    public string? Organization { get; set; }
                }
                """);
        }
        var hooks = Path.Combine(Path.GetDirectoryName(project)!, "Hooks.targets");
        var document = XDocument.Load(hooks);
        document.Root!.Add(
            new XElement("Target", new XAttribute("Name", "ObserveBeforeRootForTest"), new XAttribute("BeforeTargets", "GenerateBicepTypeGenerationPackage"),
                new XElement("Message", new XAttribute("Importance", "high"), new XAttribute("Text", "TGTEST_BEFORE_ROOT_WRITES|@(FileWrites, '|')"))),
            new XElement("Target", new XAttribute("Name", "ObserveRootForTest"), new XAttribute("AfterTargets", "GenerateBicepTypeGenerationPackage"),
                new XElement("Error", new XAttribute("Condition", "'@(BicepTypeGenerationPackageOutput)' == ''"), new XAttribute("Text", "TEST: no current package item.")),
                new XElement("Message", new XAttribute("Importance", "high"),
                    new XAttribute("Text", "TGTEST_PACKAGE|@(BicepTypeGenerationPackageOutput->'%(Identity)|%(Changed)|%(ProjectPath)|%(TargetFramework)')")),
                new XElement("Message", new XAttribute("Importance", "high"), new XAttribute("Text", "TGTEST_AFTER_ROOT_WRITES|@(FileWrites, '|')"))));
        document.Save(hooks);
        return project;
    }

    internal async Task<string> UpgradeVersionAsync()
    {
        if (upgradedVersion is not null) { return upgradedVersion; }
        await PackAsync("Build", "Pack_Upgrade.log", "-p:OverrideBuildNumberOffset=1000");
        var package = Directory.GetFiles(Feed, "Bicep.TypeGeneration.Build.*.nupkg").Single(path =>
            !Path.GetFileName(path).Equals($"Bicep.TypeGeneration.Build.{Version}.nupkg", StringComparison.OrdinalIgnoreCase));
        using var zip = ZipFile.OpenRead(package);
        using var stream = zip.Entries.Single(entry => entry.FullName.EndsWith(".nuspec", StringComparison.Ordinal)).Open();
        upgradedVersion = XDocument.Load(stream).Descendants().Single(element => element.Name.LocalName == "version").Value;
        Assert.NotEqual(Version, upgradedVersion);
        return upgradedVersion;
    }

    private async Task PackAsync(string name, string logName, params string[] properties)
    {
        // These commands share repository obj files; consumer builds remain independently parallel.
        await PackageBuildLock.WaitAsync();
        try
        {
            var project = Path.Combine(RealProjectFixture.RepositoryRoot, "src", $"Azure.Deployments.Extensibility.TypeGeneration.{name}",
                $"Azure.Deployments.Extensibility.TypeGeneration.{name}.csproj");
            var result = await RealProjectFixture.RunProcessAsync(RealProjectFixture.RepositoryRoot,
                ["pack", project, "--configuration", Configuration, "--no-restore", "--output", Feed, "--nologo", "-nr:false", .. properties]);
            File.WriteAllText(Path.Combine(Root, logName), result.Output + result.Error);
            Assert.True(result.ExitCode == 0, result.Output + result.Error);
        }
        finally { PackageBuildLock.Release(); }
    }

    internal Task<PackageBuildResult> BuildAsync(string project, string target = "Build", params string[] properties) =>
        RunBuildAsync(project, ["msbuild", project, "-t:" + target, "-p:Configuration=Release", "-nologo", "-m:2", "-nr:false", "-v:minimal", .. properties]);

    internal Task<PackageBuildResult> DotnetBuildAsync(string project, params string[] switches) =>
        RunBuildAsync(project, ["build", project, "--configuration", "Release", "--nologo", "-m:2", "-nr:false", "-v:minimal", .. switches]);

    internal Task<PackageBuildResult> DotnetCleanAsync(string project, params string[] switches) =>
        RunBuildAsync(project, ["clean", project, "--configuration", "Release", "--nologo", "-m:2", "-nr:false", "-v:minimal", .. switches]);

    private async Task<PackageBuildResult> RunBuildAsync(string project, string[] arguments)
    {
        var binlog = Path.Combine(Root, $"Build_{Interlocked.Increment(ref invocation):D4}.binlog");
        var result = await InvokeAsync(project, [.. arguments, "-bl:" + binlog]);
        var inspected = await RealProjectFixture.RunProcessAsync(RealProjectFixture.RepositoryRoot, [Inspector, binlog]);
        Assert.True(inspected.ExitCode == 0, inspected.Error + inspected.Output);
        using var counts = JsonDocument.Parse(inspected.Output);
        var tasks = counts.RootElement.GetProperty("Tasks").EnumerateObject().ToDictionary(value => value.Name, value => value.Value.GetInt32(), StringComparer.Ordinal);
        var targets = counts.RootElement.GetProperty("Targets").EnumerateObject().ToDictionary(value => value.Name, value => value.Value.GetInt32(), StringComparer.Ordinal);
        File.WriteAllText(Path.ChangeExtension(binlog, ".counts.json"), inspected.Output);
        return new(result.ExitCode, result.Output + result.Error, tasks, targets, binlog, counts.RootElement.Clone());
    }

    private async Task<ProcessResult> InvokeAsync(string project, string[] args)
    {
        var id = Interlocked.Increment(ref invocation);
        File.WriteAllText(Path.Combine(Root, $"Command_{id:D4}.json"), JsonSerializer.Serialize(new { Project = project, Arguments = args, PackageCache = Cache }));
        var result = await RealProjectFixture.RunProcessAsync(Path.GetDirectoryName(project)!, args,
            new Dictionary<string, string> { ["NUGET_PACKAGES"] = Cache, ["MSBUILDTARGETOUTPUTLOGGING"] = "1", ["MSBUILDLOGTASKINPUTS"] = "1" });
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
    IReadOnlyDictionary<string, int> Targets, string Binlog, JsonElement Evidence)
{
    public int Count(string name) => Tasks.GetValueOrDefault(name);
    public void Passed() => Assert.True(ExitCode == 0, Log);
}
