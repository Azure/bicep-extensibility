// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Text.RegularExpressions;
using Azure.Deployments.Extensibility.TypeGeneration.Manifest;
using Bicep.TypeGeneration.MSBuild.Production;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

namespace Bicep.TypeGeneration.MSBuild.Tasks;

public sealed class BicepTypeGenerationCompleteProjectBuild : ProductionTask
{
    [Required] public ITaskItem? Plan { get; set; }
    [Required] public ITaskItem? CurrentPlan { get; set; }
    public ITaskItem[] VerifiedArtifact { get; set; } = [];
    public bool Prepared { get; set; }
    public string BuildingProject { get; set; } = "";
    public string DesignTimeBuild { get; set; } = "";
    public string SkipCompilerExecution { get; set; } = "";
    [Output] public ITaskItem? LocalArtifact { get; private set; }
    protected override void ClearOutputs() => LocalArtifact = null;

    protected override void Run()
    {
        ProductionPaths.Check(Prepared && VerifiedArtifact.Length == 1 &&
            ProductionPaths.Boolean(BuildingProject, nameof(BuildingProject)) &&
            !ProductionPaths.Boolean(DesignTimeBuild, nameof(DesignTimeBuild)) &&
            !ProductionPaths.Boolean(SkipCompilerExecution, nameof(SkipCompilerExecution)),
            "The normal Build did not produce exactly one current verified contribution.");
        var plan = OutputPlan.FromItem(Plan);
        ValidateCurrent(plan);
        ProductionPaths.Check(plan == OutputPlan.FromItem(CurrentPlan), "The output plan changed after local production.");
        var item = VerifiedArtifact[0];
        ProductionPaths.Check(ProductionPaths.Comparer.Equals(item.ItemSpec, plan.CarrierPath) &&
            ProductionPaths.Comparer.Equals(item.GetMetadata("CarrierPath"), plan.CarrierPath) &&
            ProductionPaths.Comparer.Equals(item.GetMetadata("ImplementationAssemblyPath"), plan.ImplementationAssemblyPath) &&
            ProductionPaths.Comparer.Equals(item.GetMetadata("ProjectPath"), plan.Context.ProjectPath) &&
            item.GetMetadata("BuildVariantKey") == plan.Context.BuildVariantKey &&
            item.GetMetadata("TargetFramework") == plan.Context.TargetFramework &&
            item.GetMetadata("ProducerVersion") == ReleaseInformation.Version && item.GetMetadata("ProtocolVersion") == "1",
            "The verified descriptor does not match the current producer.");
        ProductionPaths.Check(File.Exists(plan.CarrierPath) && File.Exists(plan.ImplementationAssemblyPath) &&
            File.Exists(plan.ProducerContextPath) && !File.Exists(plan.PendingMarkerPath), "The local producer is incomplete.");
        TypeGenerationManifestChecks.Digest(item.GetMetadata("ManifestContentHash"), "/descriptor/manifestContentHash");
        ProductionPaths.Check(Guid.TryParseExact(item.GetMetadata("AssemblyMvid"), "D", out var mvid) && mvid != Guid.Empty, "The descriptor MVID is invalid.");
        Cancellation.ThrowIfCancellationRequested();
        LocalArtifact = new TaskItem(item);
    }
}

public sealed class BicepTypeGenerationValidateOuterBuildPlans : ProductionTask
{
    [Required] public ITaskItem[] DispatchProjects { get; set; } = [];
    [Required] public ITaskItem[] Plans { get; set; } = [];

    protected override void Run()
    {
        _ = Globals();
        ProductionPaths.Check(DispatchProjects.Length > 0 && DispatchProjects.Length == Plans.Length, "Every SDK inner dispatch requires exactly one output plan.");
        var plans = Plans.Select(OutputPlan.FromItem).ToArray();
        var project = ProductionPaths.File(ProjectPath, Path.GetDirectoryName(ProjectPath)!);
        var requested = new HashSet<string>(StringComparer.Ordinal);
        foreach (var dispatch in DispatchProjects)
        {
            var assignments = dispatch.GetMetadata("AdditionalProperties").Split(';', StringSplitOptions.RemoveEmptyEntries);
            var frameworks = assignments.Where(value => value.StartsWith("TargetFramework=", StringComparison.OrdinalIgnoreCase)).ToArray();
            ProductionPaths.Check(frameworks.Length == 1, "The SDK inner request must specify exactly one TargetFramework.");
            var framework = frameworks[0]["TargetFramework=".Length..];
            ProductionPaths.Check(requested.Add(framework) &&
                ProductionPaths.Comparer.Equals(ProductionPaths.File(dispatch.ItemSpec, Path.GetDirectoryName(project)!), project) &&
                plans.Count(plan => ProductionPaths.Comparer.Equals(plan.Context.ProjectPath, project) && plan.Context.TargetFramework == framework) == 1,
                "Missing, duplicate, or unexpected inner-build output plan.");
        }
        for (var index = 0; index < plans.Length; index++)
        {
            for (var other = index + 1; other < plans.Length; other++)
            {
                var first = plans[index];
                var second = plans[other];
                ProductionPaths.Check(!ProductionPaths.Within(first.IntermediateDirectory, second.IntermediateDirectory) &&
                    !ProductionPaths.Within(second.IntermediateDirectory, first.IntermediateDirectory),
                    $"Inner builds '{first.Context.TargetFramework}' and '{second.Context.TargetFramework}' share intermediate output locations.");
                var firstFiles = first.ArtifactPaths.Concat(first.GeneratePackage ? [first.PackagePath] : []).ToArray();
                var secondFiles = second.ArtifactPaths.Concat(second.GeneratePackage ? [second.PackagePath] : []).ToArray();
                ProductionPaths.Check(!firstFiles.Intersect(secondFiles, ProductionPaths.Comparer).Any() &&
                    !firstFiles.Any(path => ProductionPaths.Within(path, second.IntermediateDirectory)) &&
                    !secondFiles.Any(path => ProductionPaths.Within(path, first.IntermediateDirectory)),
                    "Inner-build compiler, state or package output paths overlap. Isolate all inner outputs before Build or Clean.");
            }
        }
    }
}

public sealed class BicepTypeGenerationCleanArtifacts : PlanningTask
{
    public ITaskItem[] CompileItems { get; set; } = [];
    public ITaskItem[] ReservedPaths { get; set; } = [];

    protected override void Run()
    {
        var plan = Resolve();
        plan.ValidateInputs(CompileItems, rejectGeneratedSources: true);
        plan.ValidateInputs(ReservedPaths, rejectGeneratedSources: false);
        if (plan.GeneratePackage && !ProductionPaths.Comparer.Equals(plan.PackagePath, plan.DefaultPackagePath) && File.Exists(plan.PackagePath))
        {
            throw new BuildConfigurationException($"Cannot establish ownership of non-default package '{plan.PackagePath}'. This producer-only stage does not implement receipt-based publication or cleanup.");
        }
        var files = new List<string> { plan.CarrierPath, plan.ProducerContextPath, plan.PendingMarkerPath, plan.DefaultPackagePath };
        if (Directory.Exists(plan.StateDirectory))
        {
            files.AddRange(Directory.EnumerateFiles(plan.StateDirectory, "producer-context.*.tmp")
                .Where(path => Regex.IsMatch(Path.GetFileName(path), "^producer-context[.][0-9a-f]{32}[.]tmp$")));
        }
        foreach (var path in files)
        {
            Cancellation.ThrowIfCancellationRequested();
            CompilationState.DeleteIfPresent(path);
        }
        if (Directory.Exists(plan.StateDirectory) && !Directory.EnumerateFileSystemEntries(plan.StateDirectory).Any())
        {
            Directory.Delete(plan.StateDirectory);
        }
    }
}
