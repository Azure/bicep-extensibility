// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Azure.Deployments.Extensibility.TypeGeneration.IO;
using Azure.Deployments.Extensibility.TypeGeneration.Manifest;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

namespace Bicep.TypeGeneration.MSBuild.Production;

internal sealed class BuildConfigurationException(string message) : Exception(message);

internal static class ProductionPaths
{
    public static StringComparer Comparer { get; } = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public static string File(string value, string directory) => TypeGenerationPaths.Resolve(Path.GetFullPath(Required(value, "file path"), directory));
    public static string Directory(string value, string directory) => Path.TrimEndingDirectorySeparator(
        TypeGenerationPaths.ResolveDirectory(Path.GetFullPath(Required(value, "directory path"), directory)));
    public static bool Within(string path, string directory) => Comparer.Equals(path, directory) ||
        path.StartsWith(Path.EndsInDirectorySeparator(directory) ? directory : directory + Path.DirectorySeparatorChar,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    public static string Required(string value, string name)
    {
        Check(!string.IsNullOrWhiteSpace(value), $"Required {name} is missing.");
        return value;
    }
    public static void Check(bool condition, string message)
    {
        if (!condition) { throw new BuildConfigurationException(message); }
    }
    public static bool Boolean(string value, string name)
    {
        if (value.Length == 0) { return false; }
        Check(bool.TryParse(value, out _), $"{name} must be true or false.");
        return bool.Parse(value);
    }
}

internal sealed record OutputPlan(
    TypeGenerationBuildContext Context, string IntermediateDirectory, string GeneratedSourceDirectory,
    string ImplementationAssemblyPath, string CarrierPath, string ProducerContextPath, string PendingMarkerPath,
    bool RootEnabled, bool IncludeProjectReferences, string RootFrameworkSelector, bool GeneratePackage, string PackagePath)
{
    public string StateDirectory => Path.GetDirectoryName(ProducerContextPath)!;
    public string DefaultPackagePath => Path.Combine(StateDirectory, "types.tgz");
    public string ReceiptPath => Path.Combine(StateDirectory, "package-ownership.json");

    public IEnumerable<string> ArtifactPaths => [ImplementationAssemblyPath, CarrierPath, ProducerContextPath, PendingMarkerPath, DefaultPackagePath, ReceiptPath];

    public TaskItem ToItem()
        => LiteralTaskItem.Create(Context.ProjectPath, Fields());

    public Dictionary<string, string> Fields() => new(StringComparer.Ordinal)
    {
        ["TargetFramework"] = Context.TargetFramework,
        ["Configuration"] = Context.Configuration,
        ["Platform"] = Context.Platform,
        ["RuntimeIdentifier"] = Context.RuntimeIdentifier ?? "",
        ["BuildVariantKey"] = Context.BuildVariantKey,
        ["ProducerVersion"] = Context.ProducerVersion,
        ["ProtocolVersion"] = "1",
        ["IntermediateDirectory"] = IntermediateDirectory,
        ["GeneratedSourceDirectory"] = GeneratedSourceDirectory,
        ["ImplementationAssemblyPath"] = ImplementationAssemblyPath,
        ["CarrierPath"] = CarrierPath,
        ["ProducerContextPath"] = ProducerContextPath,
        ["PendingMarkerPath"] = PendingMarkerPath,
        ["RootEnabled"] = RootEnabled ? "true" : "false",
        ["IncludeProjectReferences"] = IncludeProjectReferences ? "true" : "false",
        ["RootFrameworkSelector"] = RootFrameworkSelector,
        ["GeneratePackage"] = GeneratePackage ? "true" : "false",
        ["PackagePath"] = PackagePath,
    };

    public static OutputPlan FromItem(ITaskItem? item)
    {
        ProductionPaths.Check(item is not null, "The current output plan is missing.");
        string Field(string name, bool empty = false)
        {
            ProductionPaths.Check(item!.MetadataNames.Cast<string>().Contains(name, StringComparer.OrdinalIgnoreCase), $"Plan metadata '{name}' is missing.");
            var value = item.GetMetadata(name);
            return empty ? value : ProductionPaths.Required(value, name);
        }
        ProductionPaths.Check(Field("ProtocolVersion") == "1", "Only protocol 1 is supported.");
        var rid = Field("RuntimeIdentifier", empty: true);
        var context = new TypeGenerationBuildContext(Field("ProducerVersion"), item!.ItemSpec, Field("TargetFramework"),
            Field("Configuration"), Field("Platform"), rid.Length == 0 ? null : rid, Field("BuildVariantKey"));
        context.Validate(ReleaseInformation.Version);
        var plan = new OutputPlan(context, Field("IntermediateDirectory"), Field("GeneratedSourceDirectory"),
            Field("ImplementationAssemblyPath"), Field("CarrierPath"), Field("ProducerContextPath"), Field("PendingMarkerPath"),
            ProductionPaths.Boolean(Field("RootEnabled"), "RootEnabled"), ProductionPaths.Boolean(Field("IncludeProjectReferences"), "IncludeProjectReferences"),
            Field("RootFrameworkSelector", empty: true), ProductionPaths.Boolean(Field("GeneratePackage"), "GeneratePackage"), Field("PackagePath", empty: true));
        plan.Validate();
        return plan;
    }

    public void Validate()
    {
        var directory = Path.GetDirectoryName(Context.ProjectPath)!;
        ProductionPaths.Check(Path.IsPathFullyQualified(Context.ProjectPath) &&
            ProductionPaths.Comparer.Equals(Context.ProjectPath, ProductionPaths.File(Context.ProjectPath, directory)), "The plan project path is not normalized.");
        ProductionPaths.Check(ProductionPaths.Comparer.Equals(IntermediateDirectory, ProductionPaths.Directory(IntermediateDirectory, directory)) &&
            ProductionPaths.Comparer.Equals(GeneratedSourceDirectory, ProductionPaths.Directory(GeneratedSourceDirectory, directory)), "Plan directories are not normalized.");
        ProductionPaths.Check(ProductionPaths.Within(GeneratedSourceDirectory, IntermediateDirectory) &&
            !ProductionPaths.Comparer.Equals(GeneratedSourceDirectory, IntermediateDirectory), "Generated files must be inside the current intermediate directory.");
        ProductionPaths.Check(!ProductionPaths.Within(GeneratedSourceDirectory, StateDirectory) &&
            !ProductionPaths.Within(StateDirectory, GeneratedSourceDirectory), "Generated source and Type Generation state directories must not overlap.");
        ProductionPaths.Check(ProductionPaths.Comparer.Equals(ProducerContextPath, Path.Combine(IntermediateDirectory, "bicep-type-generation", "producer-context.json")) &&
            ProductionPaths.Comparer.Equals(PendingMarkerPath, Path.Combine(StateDirectory, "compilation.pending")) &&
            ProductionPaths.Comparer.Equals(CarrierPath, Path.Combine(GeneratedSourceDirectory, ReleaseInformation.GeneratorAssembly,
                ReleaseInformation.GeneratorType, TypeGenerationManifestCarrier.HintName)), "The plan does not use the packaged artifact layout.");
        var paths = ArtifactPaths.ToArray();
        ProductionPaths.Check(paths.Distinct(ProductionPaths.Comparer).Count() == paths.Length, "Producer artifact paths overlap.");
        foreach (var path in paths)
        {
            ProductionPaths.Check(Path.IsPathFullyQualified(path) && ProductionPaths.Comparer.Equals(path, ProductionPaths.File(path, directory)), "Artifact paths must be normalized absolute files.");
            ProductionPaths.Check(!ProductionPaths.Comparer.Equals(path, Context.ProjectPath), "An artifact path overlaps the project file.");
        }
        ProductionPaths.Check(GeneratePackage ? PackagePath.Length > 0 : PackagePath.Length == 0, "The package path does not match root selection.");
    }

    public byte[] StampBytes()
    {
        using var stream = new MemoryStream();
        using (var writer = TypeGenerationManifestChecks.Writer(stream))
        {
            writer.WriteStartObject();
            writer.WriteBoolean("formalBuild", true);
            writer.WritePropertyName("context");
            Context.Write(writer);
            writer.WriteStartObject("artifacts");
            writer.WriteString("intermediateDirectory", IntermediateDirectory);
            writer.WriteString("generatedSourceDirectory", GeneratedSourceDirectory);
            writer.WriteString("implementationAssemblyPath", ImplementationAssemblyPath);
            writer.WriteString("carrierPath", CarrierPath);
            writer.WriteString("producerContextPath", ProducerContextPath);
            writer.WriteString("pendingMarkerPath", PendingMarkerPath);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }
        return stream.ToArray();
    }

    public IEnumerable<ITaskItem> GetProtectedInputs(IEnumerable<ITaskItem> reserved, IEnumerable<ITaskItem> noneItems, string defaultItemsProjectPath)
    {
        var directory = Path.GetDirectoryName(Context.ProjectPath)!;
        var defaultItems = defaultItemsProjectPath.Length == 0 ? null : ProductionPaths.File(defaultItemsProjectPath, directory);
        foreach (var item in reserved) { yield return item; }
        foreach (var item in noneItems)
        {
            var definingProject = item.GetMetadata("DefiningProjectFullPath");
            // A published in-project package is picked up by the SDK's next default None glob.
            // Explicit items and metadata updates remain protected; publication still checks ownership.
            if (GeneratePackage && defaultItems is not null && definingProject.Length > 0 && !string.IsNullOrWhiteSpace(item.ItemSpec) &&
                ProductionPaths.Comparer.Equals(ProductionPaths.File(item.ItemSpec, directory), PackagePath) &&
                ProductionPaths.Comparer.Equals(ProductionPaths.File(definingProject, directory), defaultItems) &&
                item.CloneCustomMetadata().Count == 0)
            {
                continue;
            }
            yield return item;
        }
    }

    public void ValidateInputs(IEnumerable<ITaskItem> inputs, bool rejectGeneratedSources)
    {
        var directory = Path.GetDirectoryName(Context.ProjectPath)!;
        foreach (var item in inputs)
        {
            if (string.IsNullOrWhiteSpace(item.ItemSpec)) { continue; }
            var path = ProductionPaths.File(item.ItemSpec, directory);
            ProductionPaths.Check(!rejectGeneratedSources || !ProductionPaths.Within(path, GeneratedSourceDirectory),
                $"Generated source '{path}' is included as author Compile input.");
            foreach (var owned in new[] { CarrierPath, ProducerContextPath, PendingMarkerPath, DefaultPackagePath, ReceiptPath })
            {
                ProductionPaths.Check(!ProductionPaths.Comparer.Equals(path, owned), $"Owned output '{owned}' overlaps an author input or reserved output.");
            }
            if (GeneratePackage)
            {
                ProductionPaths.Check(!ProductionPaths.Comparer.Equals(path, PackagePath), $"Package output '{PackagePath}' overlaps an input or reserved output.");
            }
        }
    }
}
