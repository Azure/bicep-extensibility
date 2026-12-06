// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Text.Json;
using System.Xml.Linq;
using Xunit;

namespace Azure.Deployments.Extensibility.TypeGeneration.Tests.Support;

internal sealed class ProjectGraphFixture(ProductionPackageFixture packages)
{
    public string DirectoryPath { get; } = Path.Combine(packages.Root, "graph space " + Guid.NewGuid().ToString("N"));

    public string Create(string name, string framework = "net10.0", string? resource = null, bool authoring = true)
    {
        var project = packages.CreateProject(Path.Combine(DirectoryPath, name), name, framework, authoring);
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(project)!, "Model.cs"), resource is null
            ? $"namespace {name}; public class Ordinary {{ public string? Value {{ get; set; }} }}"
            : Resource(name, resource));
        var hooks = new XDocument(new XElement("Project",
            new XElement("UsingTask", new XAttribute("TaskName", "GraphObserver"), new XAttribute("AssemblyFile", packages.Inspector))));
        foreach (var (stage, when, target, items) in new[]
        {
            ("Build", "AfterTargets", "CompleteBicepTypeGenerationProjectBuild", "@(_BicepTypeGenerationRecordedLocalArtifact)"),
            ("Query", "BeforeTargets", "GetBicepTypeGenerationContributionArtifacts", "@(_BicepTypeGenerationLocalArtifact)"),
            ("Prepared", "AfterTargets", "CaptureBicepTypeGenerationReferenceRequests", "@(_MSBuildProjectReferenceExistent)"),
            ("Selected", "AfterTargets", "SelectBicepTypeGenerationDirectReferences", "@(_BicepTypeGenerationSelectedReferences)"),
            ("Response", "AfterTargets", "GetBicepTypeGenerationContributionArtifacts", "@(_BicepTypeGenerationCollectedArtifacts)"),
            ("Root", "AfterTargets", "GenerateBicepTypeGenerationPackage", "@(_BicepTypeGenerationRootSelection)"),
        })
        {
            hooks.Root!.Add(new XElement("Target", new XAttribute("Name", "ObserveGraph" + stage), new XAttribute(when, target),
                new XElement("GraphObserver", new XAttribute("Stage", stage), new XAttribute("ProjectPath", "$(MSBuildProjectFullPath)"),
                    new XAttribute("Framework", "$(TargetFramework)"), new XAttribute("Items", items),
                    new XAttribute("Packages", "@(BicepTypeGenerationPackageOutput)"), new XAttribute("FileWrites", "@(FileWrites)"))));
        }
        hooks.Save(Path.Combine(Path.GetDirectoryName(project)!, "Hooks.targets"));
        return project;
    }

    public static string Resource(string scope, string resource, string type = "string?") => $$"""
        using Azure.Deployments.Extensibility.TypeGeneration.Attributes;
        namespace {{scope}};
        [ResourceType("{{resource}}", "v1")]
        public class Model { public {{type}} Value { get; set; } }
        """;

    public static void Reference(string parent, string child, params (string Name, string Value)[] metadata)
    {
        var document = XDocument.Load(parent);
        document.Root!.Add(new XElement("ItemGroup", new XElement("ProjectReference", new XAttribute("Include", child),
            metadata.Select(value => new XElement(value.Name, value.Value)))));
        document.Save(parent);
    }

    public static void Settings(string project, params (string Name, string Value)[] properties)
    {
        var path = Path.Combine(Path.GetDirectoryName(project)!, "Settings.props");
        var document = XDocument.Load(path);
        foreach (var (name, value) in properties) { document.Root!.Element("PropertyGroup")!.SetElementValue(name, value); }
        document.Save(path);
    }

    public static void Root(string project, bool recursive = true) => Settings(project,
        ("BicepTypeGenerationEnabled", "true"), ("BicepTypeGenerationIncludeProjectReferences", recursive ? "true" : "false"),
        ("BicepExtensionName", "Contoso"), ("BicepExtensionVersion", "1.2"));

    public static void Source(string project, string source) => File.WriteAllText(Path.Combine(Path.GetDirectoryName(project)!, "Model.cs"), source);

    public static void RemoveBuildPackage(string project)
    {
        var document = XDocument.Load(project);
        document.Descendants("PackageReference").Single(item => (string?)item.Attribute("Include") == "Bicep.TypeGeneration.Build").Remove();
        document.Save(project);
    }

    public void UseSharedBuildPackage(params string[] projects)
    {
        new XDocument(new XElement("Project", new XElement("ItemGroup", new XElement("PackageReference",
            new XAttribute("Include", "Bicep.TypeGeneration.Build"), new XAttribute("Version", packages.Version),
            new XAttribute("PrivateAssets", "all"))))).Save(Path.Combine(DirectoryPath, "Directory.Build.props"));
        foreach (var project in projects) { RemoveBuildPackage(project); }
    }

    public static void Hook(string project, string name, string when, string target, params object[] content)
    {
        var path = Path.Combine(Path.GetDirectoryName(project)!, "Hooks.targets");
        var document = XDocument.Load(path);
        document.Root!.Add(new XElement("Target", new XAttribute("Name", name), new XAttribute(when, target), content));
        document.Save(path);
    }

    public static GraphObservation[] Observe(PackageBuildResult result, string stage, string? project = null) =>
        result.Evidence.GetProperty("GraphObservations").Deserialize<GraphObservation[]>()!
            .Where(value => value.Stage == stage && (project is null || value.Project == project)).ToArray();

    public static GraphObservation RootResult(PackageBuildResult result, string project) => Assert.Single(Observe(result, "Root", project));

    public static int Tasks(PackageBuildResult result, string task, string project) => result.Evidence.GetProperty("TaskEvents")
        .EnumerateArray().Count(value => value.GetProperty("Name").GetString() == task && value.GetProperty("Project").GetString() == project);
}

internal sealed record GraphItem(string ItemSpec, Dictionary<string, string> Metadata);
internal sealed record GraphObservation(string Stage, string Project, string Framework, string Variant,
    Dictionary<string, string> Globals, GraphItem[] Items, string[] Packages, string[] FileWrites);
