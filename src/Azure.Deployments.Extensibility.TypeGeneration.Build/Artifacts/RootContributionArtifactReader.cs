// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Azure.Deployments.Extensibility.TypeGeneration.Manifest;

namespace Bicep.TypeGeneration.MSBuild.Artifacts;

internal sealed record VerifiedRootContribution(ManifestArtifactDescriptor Artifact, TypeGenerationDecodedContribution Decoded);

internal sealed class RootContributionArtifactReader(Func<string, Stream>? open = null)
{
    public VerifiedRootContribution ReadVerified(ManifestArtifactDescriptor descriptor, string expectedVersion, CancellationToken cancellationToken = default)
    {
        var selected = descriptor.Normalize(expectedVersion);
        RequireCompleted(selected);
        var result = ContributionArtifactVerifier.Read(selected.Context, selected.CarrierPath, selected.ImplementationAssemblyPath,
            expectedVersion, cancellationToken, selected, open);
        RequireCompleted(selected);
        return new(selected, result.Decoded);
    }

    internal static void RequireCompleted(ManifestArtifactDescriptor descriptor)
    {
        foreach (var path in new[] { descriptor.CarrierPath, descriptor.ImplementationAssemblyPath, descriptor.ProducerContextPath })
        {
            var attributes = File.GetAttributes(path);
            ManifestArtifactDescriptor.Require((attributes & FileAttributes.Directory) == 0, $"Expected a selected artifact file at '{path}'.");
        }
        try
        {
            _ = File.GetAttributes(descriptor.PendingMarkerPath);
        }
        catch (FileNotFoundException) { return; }
        catch (DirectoryNotFoundException) { return; }
        throw new ContributionArtifactException($"Producer '{descriptor.BuildInstance.ProjectPath}' has an unfinished compilation attempt at '{descriptor.PendingMarkerPath}'.");
    }
}
