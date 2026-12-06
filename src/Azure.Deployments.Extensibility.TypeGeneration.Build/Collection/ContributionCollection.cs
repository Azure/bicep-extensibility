// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Immutable;
using Bicep.TypeGeneration.MSBuild.Artifacts;
using Bicep.TypeGeneration.MSBuild.Production;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

namespace Bicep.TypeGeneration.MSBuild.Collection;

internal static class ContributionCollection
{
    public static TaskItem[] ValidateChild(string projectPath, ITaskItem[] references, ITaskItem[] items, string expectedVersion,
        CancellationToken cancellationToken)
    {
        ProductionPaths.Check(references.Length == 1, "A child-response batch must contain exactly one selected direct reference.");
        var reference = references[0];
        var child = ProjectReferenceRequests.ProjectPath(reference, projectPath);
        ManifestArtifactDescriptor.Require(items.Length > 0, $"Selected child '{child}' returned no local contribution descriptor.");
        var decoded = items.Select(item => ManifestArtifactDescriptorItemCodec.Decode(item, expectedVersion)).ToImmutableArray();
        var local = decoded[0];
        ManifestArtifactDescriptor.Require(ProductionPaths.Comparer.Equals(local.BuildInstance.ProjectPath, child),
            $"Selected child '{child}' did not return its own local contribution first; received '{local.BuildInstance.ProjectPath}'.");
        CheckAssignment(reference, "TargetFramework", local.BuildInstance.TargetFramework);
        CheckAssignment(reference, "Configuration", local.BuildInstance.Configuration);
        CheckAssignment(reference, "Platform", local.BuildInstance.Platform);
        ManifestArtifactDescriptor.Require(decoded.Count(item => ProjectBuildInstanceComparer.Instance.Equals(item.BuildInstance, local.BuildInstance)) == 1,
            $"Selected child '{child}' must return exactly one local descriptor, followed by its descendants.");
        return OrderLocalFirst(local, decoded, expectedVersion, cancellationToken);
    }

    public static TaskItem[] Combine(ITaskItem local, ITaskItem[] children, string expectedVersion, CancellationToken cancellationToken)
    {
        var own = ManifestArtifactDescriptorItemCodec.Decode(local, expectedVersion);
        var all = ImmutableArray.Create(own).AddRange(children.Select(item => ManifestArtifactDescriptorItemCodec.Decode(item, expectedVersion)));
        return OrderLocalFirst(own, all, expectedVersion, cancellationToken);
    }

    private static TaskItem[] OrderLocalFirst(ManifestArtifactDescriptor local, ImmutableArray<ManifestArtifactDescriptor> all,
        string expectedVersion, CancellationToken cancellationToken)
    {
        var checkedSet = ManifestArtifactSetValidator.ValidateAndDeduplicate(new(local, all), local.BuildInstance, expectedVersion, true, cancellationToken);
        return checkedSet.OrderBy(item => ProjectBuildInstanceComparer.Instance.Equals(item.BuildInstance, local.BuildInstance) ? 0 : 1)
            .Select(ManifestArtifactDescriptorItemCodec.Encode).ToArray();
    }

    private static void CheckAssignment(ITaskItem reference, string field, string actual)
    {
        // Validate explicit scalar constraints only; MSBuild still owns the complete request.
        if ((reference.GetMetadata("UndefineProperties") + ";" + reference.GetMetadata(ProjectReferenceRequests.EffectiveRemove))
                .Split(';').Any(value => value.Trim().Equals(field, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }
        var properties = reference.GetMetadata("Properties");
        var expected = Constraint(properties.Length > 0 ? properties :
            string.Join(";", reference.GetMetadata("SetConfiguration"), reference.GetMetadata("SetPlatform"), reference.GetMetadata("SetTargetFramework")), field);
        var additional = Constraint(reference.GetMetadata("AdditionalProperties"), field);
        if (additional.Found) { expected = additional; }
        if (expected.Found && !expected.Ambiguous)
        {
            ManifestArtifactDescriptor.Require(expected.Value == actual,
                $"Selected child '{reference.ItemSpec}' returned {field}='{actual}', not the resolved assignment '{field}={expected.Value}'.");
        }
    }

    private static (bool Found, bool Ambiguous, string Value) Constraint(string assignments, string field)
    {
        var found = false;
        var value = "";
        foreach (var assignment in assignments.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var equal = assignment.IndexOf('=');
            if (equal < 0 || !assignment[..equal].Trim().Equals(field, StringComparison.OrdinalIgnoreCase)) { continue; }
            var candidate = ProjectCollection.Unescape(assignment[(equal + 1)..].Trim());
            if (found && candidate != value) { return (true, true, ""); }
            found = true;
            value = candidate;
        }
        return (found, false, value);
    }
}
