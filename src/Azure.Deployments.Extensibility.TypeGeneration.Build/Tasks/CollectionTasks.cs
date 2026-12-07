// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Bicep.TypeGeneration.MSBuild.Collection;
using Bicep.TypeGeneration.MSBuild.Production;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

namespace Bicep.TypeGeneration.MSBuild.Tasks;

public sealed class BicepTypeGenerationCaptureDirectReferences : ProductionTask
{
    public ITaskItem[] References { get; set; } = [];
    [Output] public ITaskItem[] MarkedReferences { get; private set; } = [];
    [Output] public ITaskItem[] DirectSnapshot { get; private set; } = [];
    protected override void ClearOutputs() { MarkedReferences = []; DirectSnapshot = []; }
    protected override void Run()
    {
        _ = Globals();
        var marked = ProjectReferenceRequests.Mark(References, Cancellation);
        var snapshot = marked.Select(item => new TaskItem(item)).ToArray();
        MarkedReferences = marked;
        DirectSnapshot = snapshot;
    }
}

public sealed class BicepTypeGenerationCaptureReferenceRequests : ProductionTask
{
    public ITaskItem[] DirectSnapshot { get; set; } = [];
    public bool DirectCaptureCompleted { get; set; }
    public ITaskItem[] PreparedReferences { get; set; } = [];
    public ITaskItem[] MissingReferences { get; set; } = [];
    public ITaskItem[] ConfiguredReferences { get; set; } = [];
    public string CommonRemoveProperties { get; set; } = "";
    public string BuildProjectReferences { get; set; } = "";
    public string BuildingInsideVisualStudio { get; set; } = "";
    public string ReferenceContinueOnError { get; set; } = "";
    [Output] public ITaskItem[] RequestSnapshot { get; private set; } = [];
    protected override void ClearOutputs() => RequestSnapshot = [];
    protected override void Run()
    {
        ProductionPaths.Check(DirectCaptureCompleted, "Normal reference preparation did not capture the original direct edges.");
        RequestSnapshot = ProjectReferenceRequests.Capture(DirectSnapshot, PreparedReferences, MissingReferences, ConfiguredReferences,
            CommonRemoveProperties, BuildProjectReferences, BuildingInsideVisualStudio, ReferenceContinueOnError, Cancellation);
    }
}

public sealed class BicepTypeGenerationSelectDirectReferences : ProductionTask
{
    [Required] public ITaskItem? LocalArtifact { get; set; }
    public ITaskItem[] DirectSnapshot { get; set; } = [];
    public ITaskItem[] RequestSnapshot { get; set; } = [];
    public bool CaptureCompleted { get; set; }
    public bool RequestsCaptured { get; set; }
    public string BuildProjectReferences { get; set; } = "";
    public string BuildingInsideVisualStudio { get; set; } = "";
    public bool SupportsVisualStudioBuild { get; set; }
    public string ReferenceContinueOnError { get; set; } = "";
    [Output] public ITaskItem[] SelectedReferences { get; private set; } = [];
    protected override void ClearOutputs() => SelectedReferences = [];
    protected override void Run()
    {
        ProductionPaths.Check(LocalArtifact is not null && CaptureCompleted && RequestsCaptured,
            "Recursive collection requires the current local query and captured normal reference requests. Run a normal Build; queries cannot prepare references.");
        var local = Artifacts.ManifestArtifactDescriptorItemCodec.Decode(LocalArtifact!, ReleaseInformation.Version);
        ProductionPaths.Check(ProductionPaths.Comparer.Equals(local.BuildInstance.ProjectPath, Path.GetFullPath(ProjectPath)),
            "Recursive collection received another project's local descriptor.");
        SelectedReferences = ProjectReferenceRequests.Select(ProjectPath, DirectSnapshot, RequestSnapshot, BuildProjectReferences,
            BuildingInsideVisualStudio, ReferenceContinueOnError, SupportsVisualStudioBuild, Cancellation);
    }
}

public sealed class BicepTypeGenerationValidateChildResponse : ProductionTask
{
    public ITaskItem[] Reference { get; set; } = [];
    public ITaskItem[] ChildArtifacts { get; set; } = [];
    [Output] public ITaskItem[] ValidatedArtifacts { get; private set; } = [];
    protected override void ClearOutputs() => ValidatedArtifacts = [];
    protected override void Run() => ValidatedArtifacts = ContributionCollection.ValidateChild(ProjectPath, Reference, ChildArtifacts,
        ReleaseInformation.Version, Cancellation);
}

public sealed class BicepTypeGenerationCombineArtifacts : ProductionTask
{
    [Required] public ITaskItem? LocalArtifact { get; set; }
    public ITaskItem[] ChildArtifacts { get; set; } = [];
    [Output] public ITaskItem[] Artifacts { get; private set; } = [];
    protected override void ClearOutputs() => Artifacts = [];
    protected override void Run()
    {
        ProductionPaths.Check(LocalArtifact is not null, "Recursive collection requires exactly one current local descriptor.");
        Artifacts = ContributionCollection.Combine(LocalArtifact!, ChildArtifacts, ReleaseInformation.Version, Cancellation);
    }
}
