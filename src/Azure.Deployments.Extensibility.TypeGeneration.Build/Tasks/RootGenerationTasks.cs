// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Immutable;
using System.Text.Json;
using Azure.Deployments.Extensibility.TypeGeneration;
using Azure.Deployments.Extensibility.TypeGeneration.Diagnostics;
using Azure.Deployments.Extensibility.TypeGeneration.Manifest;
using Bicep.TypeGeneration.MSBuild.Aggregation;
using Bicep.TypeGeneration.MSBuild.Artifacts;
using Bicep.TypeGeneration.MSBuild.Production;
using Bicep.TypeGeneration.MSBuild.Publication;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

namespace Bicep.TypeGeneration.MSBuild.Tasks;

public sealed class BicepTypeGenerationValidateLocalArtifact : ProductionTask
{
    public ITaskItem[] RecordedArtifact { get; set; } = [];
    public bool BuildCompleted { get; set; }
    [Required] public string TargetFramework { get; set; } = "";
    [Required] public string Configuration { get; set; } = "";
    [Required] public string Platform { get; set; } = "";
    public string RuntimeIdentifier { get; set; } = "";
    [Output] public ITaskItem? LocalArtifact { get; private set; }

    protected override void ClearOutputs() => LocalArtifact = null;
    protected override void Run()
    {
        ProductionPaths.Check(BuildCompleted && RecordedArtifact.Length == 1,
            "No current normal Build completion is available. Run a normal Build in this session; an artifact query cannot build or reuse old success state.");
        var project = ManifestArtifactDescriptor.NormalizePath(ProjectPath);
        var context = new TypeGenerationBuildContext(ReleaseInformation.Version, project, TargetFramework, Configuration, Platform,
            RuntimeIdentifier.Length == 0 ? null : RuntimeIdentifier, TypeGenerationManifestCodec.BuildVariantKey(Globals(), Cancellation));
        context.Validate(ReleaseInformation.Version);
        _ = LocalArtifactState.Validate(RecordedArtifact[0], ProjectBuildInstanceKey.From(context));
        Cancellation.ThrowIfCancellationRequested();
        LocalArtifact = new TaskItem(RecordedArtifact[0]);
    }
}

public sealed class BicepTypeGenerationGeneratePackage : PlanningTask
{
    [Required] public ITaskItem? Plan { get; set; }
    [Required] public ITaskItem? RootArtifact { get; set; }
    [Required] public ITaskItem[] Artifacts { get; set; } = [];
    public bool BuildCompleted { get; set; }
    public string ExtensionName { get; set; } = "";
    public string ExtensionVersion { get; set; } = "";
    public string ExtensionIsSingleton { get; set; } = "";
    public ITaskItem[] CompileItems { get; set; } = [];
    public ITaskItem[] ReservedPaths { get; set; } = [];
    public ITaskItem[] NoneItems { get; set; } = [];
    public string DefaultItemsProjectPath { get; set; } = "";
    [Output] public ITaskItem? PackageOutput { get; private set; }

    protected override void ClearOutputs() => PackageOutput = null;
    protected override void Run()
    {
        ProductionPaths.Check(BuildCompleted, "Root generation requires current normal Build completion.");
        var plan = OutputPlan.FromItem(Plan);
        ValidateCurrent(plan);
        var current = Resolve();
        ProductionPaths.Check(plan == current, "The root output plan changed after local Build completion.");
        ProductionPaths.Check(plan.GeneratePackage, "This inner build is not selected for root package generation.");
        ProductionPaths.Check(RootArtifact is not null, "The current root descriptor is missing.");
        var key = ProjectBuildInstanceKey.From(plan.Context);
        var root = LocalArtifactState.Validate(RootArtifact!, key, plan);
        var selected = Artifacts.Select(item => ManifestArtifactDescriptorItemCodec.Decode(item, ReleaseInformation.Version)).ToImmutableArray();
        _ = ManifestArtifactSetValidator.ValidateAndDeduplicate(new(root, selected), key, ReleaseInformation.Version, plan.IncludeProjectReferences, Cancellation);
        plan.ValidateInputs(CompileItems, rejectGeneratedSources: true);
        var protectedInputs = plan.GetProtectedInputs(ReservedPaths, NoneItems, DefaultItemsProjectPath).ToArray();
        plan.ValidateInputs(protectedInputs, rejectGeneratedSources: false);
        var directory = Path.GetDirectoryName(plan.Context.ProjectPath)!;
        var protectedPaths = CompileItems.Concat(protectedInputs).Where(item => !string.IsNullOrWhiteSpace(item.ItemSpec))
            .Select(item => ProductionPaths.File(item.ItemSpec, directory)).Distinct(ProductionPaths.Comparer).ToImmutableArray();
        var frameworks = TargetFrameworks.Length == 0 ? [TargetFramework] :
            TargetFrameworks.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToImmutableArray();
        var output = new PackageOutputRequest(new(plan.Context.ProjectPath, plan.Context.TargetFramework, plan.IntermediateDirectory),
            plan.PackagePath, protectedPaths, frameworks, plan.RootFrameworkSelector.Length == 0 ? null : plan.RootFrameworkSelector);
        var metadata = new ExtensionBuildMetadata(ExtensionName, ExtensionVersion,
            ProductionPaths.Boolean(ExtensionIsSingleton, "BicepExtensionIsSingleton"));
        ProductionPaths.Check(BuildEngine is IBuildEngine8, "Type Generation root reporting requires the supported MSBuild warning-policy API.");
        var engine = (IBuildEngine8)BuildEngine;
        var result = new RootPackageGenerationService(warningsAsErrors: engine.ShouldTreatWarningAsError,
            stageCompleted: (stage, elapsed) => Log.LogMessage(MessageImportance.Low, "TGSTAGE|" + JsonSerializer.Serialize(new
            {
                Project = plan.Context.ProjectPath, Framework = plan.Context.TargetFramework,
                Stage = stage.ToString(), Milliseconds = elapsed.TotalMilliseconds,
            })))
            .GenerateAsync(new(key, new(root, selected), ReleaseInformation.Version, plan.IncludeProjectReferences, metadata, output, true), Cancellation)
            .GetAwaiter().GetResult();
        RootDiagnosticReporter.Report(Log, result.Diagnostics, engine.ShouldTreatWarningAsError);
        if (!result.Succeeded)
        {
            if (!Log.HasLoggedErrors)
            {
                Log.LogError(null, TypeGenDiagnosticCodes.PackagePublication, null, ProjectPath, 0, 0, 0, 0,
                    "Root generation did not return a successful package. See the preceding diagnostics.");
            }
            return;
        }
        if (Log.HasLoggedErrors) { return; }
        PackageOutput = LiteralTaskItem.Create(result.PackagePath!, new Dictionary<string, string>
        {
            ["ProjectPath"] = plan.Context.ProjectPath,
            ["TargetFramework"] = plan.Context.TargetFramework,
            ["Changed"] = result.Changed ? "true" : "false",
        });
        Log.LogMessage(MessageImportance.Normal, "Type Generation {0} package '{1}'.", result.Changed ? "published" : "reused", result.PackagePath);
    }
}
