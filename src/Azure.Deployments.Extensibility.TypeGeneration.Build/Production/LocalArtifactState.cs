// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Bicep.TypeGeneration.MSBuild.Artifacts;
using Microsoft.Build.Framework;

namespace Bicep.TypeGeneration.MSBuild.Production;

internal static class LocalArtifactState
{
    public static ManifestArtifactDescriptor Validate(ITaskItem item, ProjectBuildInstanceKey current, OutputPlan? plan = null)
    {
        var descriptor = ManifestArtifactDescriptorItemCodec.Decode(item, ReleaseInformation.Version);
        ProductionPaths.Check(ProjectBuildInstanceComparer.Instance.Equals(descriptor.BuildInstance, current),
            "The recorded local descriptor does not belong to the current project build instance.");
        if (plan is not null)
        {
            ProductionPaths.Check(ProductionPaths.Comparer.Equals(descriptor.CarrierPath, plan.CarrierPath) &&
                ProductionPaths.Comparer.Equals(descriptor.ImplementationAssemblyPath, plan.ImplementationAssemblyPath) &&
                ProductionPaths.Comparer.Equals(descriptor.ProducerContextPath, plan.ProducerContextPath) &&
                ProductionPaths.Comparer.Equals(descriptor.PendingMarkerPath, plan.PendingMarkerPath),
                "The local descriptor differs from the current validated producer layout.");
        }
        RootContributionArtifactReader.RequireCompleted(descriptor);
        return descriptor;
    }
}
