// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Azure.Deployments.Extensibility.TypeGeneration.Diagnostics;
using Azure.Deployments.Extensibility.TypeGeneration.IO;
using Azure.Deployments.Extensibility.TypeGeneration.Manifest;
using Bicep.TypeGeneration.MSBuild.Artifacts;
using Bicep.TypeGeneration.MSBuild.Production;
using Bicep.TypeGeneration.MSBuild.Publication;
using Microsoft.Build.Framework;

namespace Bicep.TypeGeneration.MSBuild.Tasks;

public abstract class ProductionTask : Microsoft.Build.Utilities.Task, ICancelableTask
{
    private readonly CancellationTokenSource cancellation = new();
    [Required] public string ProjectPath { get; set; } = "";
    protected CancellationToken Cancellation => cancellation.Token;
    public void Cancel() => cancellation.Cancel();
    protected virtual void ClearOutputs() { }
    protected abstract void Run();

    public sealed override bool Execute()
    {
        ClearOutputs();
        try
        {
            Cancellation.ThrowIfCancellationRequested();
            Run();
            return !Log.HasLoggedErrors;
        }
        catch (OperationCanceledException)
        {
            ClearOutputs();
            Log.LogError("Type Generation was cancelled.");
            return false;
        }
        catch (Exception error) when (error is BuildConfigurationException or ContributionArtifactException or TypeGenerationManifestException
            or TypeGenerationPathException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            ClearOutputs();
            var code = error is PackageOwnershipException ? TypeGenDiagnosticCodes.PackageOwnership :
                error is TypeGenerationManifestException ? TypeGenDiagnosticCodes.InvalidManifest :
                error is ContributionArtifactException ? TypeGenDiagnosticCodes.InvalidContributionArtifact : TypeGenDiagnosticCodes.InvalidBuildConfiguration;
            Log.LogError(null, code, null, ProjectPath, 0, 0, 0, 0, error.Message);
            return false;
        }
    }

    internal IReadOnlyDictionary<string, string> Globals()
    {
        ProductionPaths.Check(BuildEngine is IBuildEngine6, "Type Generation requires a supported MSBuild host with IBuildEngine6.GetGlobalProperties.");
        var properties = ((IBuildEngine6)BuildEngine).GetGlobalProperties();
        string[] policy = ["BicepTypeGenerationEnabled", "BicepTypeGenerationIncludeProjectReferences", "BicepTypeGenerationTargetFramework",
            "BicepTypeGenerationOutputPath", "BicepExtensionName", "BicepExtensionVersion", "BicepExtensionIsSingleton"];
        foreach (var name in properties.Keys)
        {
            ProductionPaths.Check(!policy.Contains(name, StringComparer.OrdinalIgnoreCase) &&
                !name.StartsWith("_BicepTypeGeneration", StringComparison.OrdinalIgnoreCase) &&
                !name.StartsWith("BicepTypeGeneration", StringComparison.OrdinalIgnoreCase),
                $"'{name}' must not be supplied as a global property. Configure author policy in the project; leave private integration properties to the package.");
        }
        return properties;
    }

    internal void ValidateCurrent(OutputPlan plan)
    {
        var properties = Globals();
        foreach (var pair in properties)
        {
            if (pair.Key.Equals("EmitCompilerGeneratedFiles", StringComparison.OrdinalIgnoreCase) ||
                pair.Key.Equals("DisableFastUpToDateCheck", StringComparison.OrdinalIgnoreCase))
            {
                ProductionPaths.Check(ProductionPaths.Boolean(pair.Value, pair.Key),
                    $"Global property '{pair.Key}' conflicts with required Type Generation production. Remove the override.");
            }
        }
        ProductionPaths.Check(plan.Context.BuildVariantKey == TypeGenerationManifestCodec.BuildVariantKey(properties, Cancellation),
            "The output plan belongs to a different effective build instance.");
        var project = ProductionPaths.File(ProjectPath, Path.GetDirectoryName(plan.Context.ProjectPath)!);
        ProductionPaths.Check(ProductionPaths.Comparer.Equals(project, plan.Context.ProjectPath), "The output plan belongs to another project.");
    }
}

public abstract class PlanningTask : ProductionTask
{
    [Required] public string TargetFramework { get; set; } = "";
    public string TargetFrameworks { get; set; } = "";
    [Required] public string Configuration { get; set; } = "";
    [Required] public string Platform { get; set; } = "";
    public string RuntimeIdentifier { get; set; } = "";
    [Required] public string IntermediateOutputPath { get; set; } = "";
    public string GeneratedFilesOutputPath { get; set; } = "";
    [Required] public ITaskItem[] IntermediateAssembly { get; set; } = [];
    public string RootEnabled { get; set; } = "";
    public string IncludeProjectReferences { get; set; } = "";
    public string RootFrameworkSelector { get; set; } = "";
    public string OutputPath { get; set; } = "";
    [Required] public ITaskItem[] PackageReferences { get; set; } = [];

    internal OutputPlan Resolve()
    {
        var globals = Globals();
        ProductionPaths.Check(PackageReferences.Count(item => item.ItemSpec.Equals(ReleaseInformation.PackageId, StringComparison.OrdinalIgnoreCase)) == 1,
            $"A direct PackageReference to {ReleaseInformation.PackageId} is required.");
        ProductionPaths.Check(Path.IsPathFullyQualified(ProjectPath), "MSBuildProjectFullPath must be absolute.");
        var project = ProductionPaths.File(ProjectPath, Path.GetDirectoryName(ProjectPath)!);
        var directory = Path.GetDirectoryName(project)!;
        var intermediate = ProductionPaths.Directory(IntermediateOutputPath, directory);
        var generated = ProductionPaths.Directory(GeneratedFilesOutputPath.Length == 0 ? Path.Combine(intermediate, "generated") : GeneratedFilesOutputPath, directory);
        ProductionPaths.Check(IntermediateAssembly.Length == 1, "Exactly one evaluated IntermediateAssembly is required.");
        var implementation = ProductionPaths.File(IntermediateAssembly[0].ItemSpec, directory);
        var frameworks = TargetFrameworks.Length == 0 ? [TargetFramework] : TargetFrameworks.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        ProductionPaths.Check(TargetFramework is "net10.0" or "netstandard2.0", "Supported producer frameworks are net10.0 and netstandard2.0.");
        ProductionPaths.Check(RootFrameworkSelector.Length == 0 ||
            (RootFrameworkSelector is "net10.0" or "netstandard2.0" && frameworks.Contains(RootFrameworkSelector, StringComparer.Ordinal)),
            "BicepTypeGenerationTargetFramework must identify a declared supported framework.");
        var enabled = ProductionPaths.Boolean(RootEnabled, "BicepTypeGenerationEnabled");
        var include = ProductionPaths.Boolean(IncludeProjectReferences, "BicepTypeGenerationIncludeProjectReferences");
        var selected = enabled && (RootFrameworkSelector.Length == 0 || RootFrameworkSelector == TargetFramework);
        var state = Path.Combine(intermediate, "bicep-type-generation");
        var package = selected ? ProductionPaths.File(OutputPath.Length == 0 ? Path.Combine(state, "types.tgz") : OutputPath, directory) : "";
        ProductionPaths.Check(!selected || RootFrameworkSelector.Length > 0 || frameworks.Length <= 1 || ProductionPaths.Within(package, intermediate),
            "A multi-target root without a selector must publish inside each inner intermediate directory.");
        var context = new TypeGenerationBuildContext(ReleaseInformation.Version, project, TargetFramework, Configuration, Platform,
            RuntimeIdentifier.Length == 0 ? null : RuntimeIdentifier, TypeGenerationManifestCodec.BuildVariantKey(globals, Cancellation));
        context.Validate(ReleaseInformation.Version);
        var plan = new OutputPlan(context, intermediate, generated, implementation,
            Path.Combine(generated, ReleaseInformation.GeneratorAssembly, ReleaseInformation.GeneratorType, TypeGenerationManifestCarrier.HintName),
            Path.Combine(state, "producer-context.json"), Path.Combine(state, "compilation.pending"),
            enabled, include, RootFrameworkSelector, selected, package);
        plan.Validate();
        if (selected)
        {
            foreach (var protectedPath in plan.ArtifactPaths.Where(path => !ProductionPaths.Comparer.Equals(path, plan.DefaultPackagePath)))
            {
                ProductionPaths.Check(!ProductionPaths.Comparer.Equals(package, protectedPath), "The package destination overlaps a producer artifact.");
            }
        }
        return plan;
    }
}

public sealed class BicepTypeGenerationValidateBuildRequest : ProductionTask
{
    protected override void Run()
    {
        // BuildOnlySettings sets the evaluated value later; only explicit globals indicate an override here.
        foreach (var pair in Globals())
        {
            if (pair.Key.Equals("BuildingProject", StringComparison.OrdinalIgnoreCase))
            {
                ProductionPaths.Check(ProductionPaths.Boolean(pair.Value, pair.Key),
                    "A normal participating Build must enter the emitting compiler path. Remove the global BuildingProject override.");
            }
        }
    }
}

public sealed class BicepTypeGenerationResolveOutputPlan : PlanningTask
{
    [Output] public ITaskItem? Plan { get; private set; }
    protected override void ClearOutputs() => Plan = null;
    protected override void Run() => Plan = Resolve().ToItem();
}

public sealed class BicepTypeGenerationCaptureContext : ProductionTask
{
    [Required] public ITaskItem? Plan { get; set; }
    [Output] public string? ContextToken { get; private set; }
    [Output] public string? ExpectedStampBase64 { get; private set; }
    protected override void ClearOutputs() { ContextToken = null; ExpectedStampBase64 = null; }
    protected override void Run()
    {
        var plan = OutputPlan.FromItem(Plan);
        ValidateCurrent(plan);
        ContextToken = Convert.ToBase64String(plan.Context.Encode());
        ExpectedStampBase64 = Convert.ToBase64String(plan.StampBytes());
    }
}
