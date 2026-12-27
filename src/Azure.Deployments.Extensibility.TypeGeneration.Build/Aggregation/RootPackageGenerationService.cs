// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Immutable;
using System.Diagnostics;
using Azure.Deployments.Extensibility.TypeGeneration;
using Azure.Deployments.Extensibility.TypeGeneration.Backend;
using Azure.Deployments.Extensibility.TypeGeneration.Diagnostics;
using Azure.Deployments.Extensibility.TypeGeneration.IO;
using Azure.Deployments.Extensibility.TypeGeneration.Manifest;
using Azure.Deployments.Extensibility.TypeGeneration.Semantics;
using Bicep.TypeGeneration.MSBuild.Artifacts;
using Bicep.TypeGeneration.MSBuild.Production;
using Bicep.TypeGeneration.MSBuild.Publication;

namespace Bicep.TypeGeneration.MSBuild.Aggregation;

internal sealed record RootPackageGenerationRequest(ProjectBuildInstanceKey CurrentRoot, CollectedContributionArtifacts Artifacts,
    string ExpectedProducerVersion, bool IncludeProjectReferences, ExtensionBuildMetadata ExtensionMetadata,
    PackageOutputRequest Output, bool CurrentBuildAuthorized);

internal enum RootPackageGenerationStage { ArtifactRead, Aggregation, Backend, Publication }

internal sealed record RootPackageGenerationResult(string? PackagePath, bool Changed,
    ImmutableArray<TypeGenerationAggregateDiagnostic> Diagnostics, TypeGenerationAggregationProvenance? Provenance)
{
    public bool Succeeded => PackagePath is not null && !Diagnostics.Any(value => value.Diagnostic.Severity == TypeGenDiagnosticSeverity.Error);
}

internal sealed class RootPackageGenerationService(
    RootContributionArtifactReader? reader = null,
    RootPackagePublisher? publisher = null,
    Func<ExtensionTypeSemanticModel, CancellationToken, TypeGenerationPackageResult>? backend = null,
    Func<string, bool>? warningsAsErrors = null,
    Action<RootPackageGenerationStage, TimeSpan>? stageCompleted = null)
{
    public async Task<RootPackageGenerationResult> GenerateAsync(RootPackageGenerationRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var fallback = Origin(request.CurrentRoot, TypeGenerationSourceProvenance.Empty);
        var diagnostics = ImmutableArray.CreateBuilder<TypeGenerationAggregateDiagnostic>();
        TypeGenerationAggregationProvenance? provenance = null;
        var failureCode = TypeGenDiagnosticCodes.InvalidArtifactSelection;
        try
        {
            ManifestArtifactDescriptor.Require(request.CurrentBuildAuthorized,
                "Root generation requires the current normal Build and authorized collection. Files cannot establish this prerequisite.");
            var selection = ManifestArtifactSetValidator.ValidateAndDeduplicate(request.Artifacts, request.CurrentRoot,
                request.ExpectedProducerVersion, request.IncludeProjectReferences, cancellationToken);
            var rootKey = request.CurrentRoot with { ProjectPath = ManifestArtifactDescriptor.NormalizePath(request.CurrentRoot.ProjectPath) };
            var root = selection.Single(value => ProjectBuildInstanceComparer.Instance.Equals(value.BuildInstance, rootKey));
            PackageOwnershipPaths.Require(ProductionPaths.Comparer.Equals(request.Output.Owner.ProjectPath, root.BuildInstance.ProjectPath) &&
                request.Output.Owner.TargetFramework == root.BuildInstance.TargetFramework &&
                ProductionPaths.Comparer.Equals(request.Output.Owner.StateDirectory, Path.GetDirectoryName(root.ProducerContextPath)),
                "The package output slot does not belong to the selected root.");
            request.Output.Validate();
            var protectedPaths = request.Output.ProtectedPaths.ToBuilder();
            foreach (var descriptor in selection)
            {
                protectedPaths.Add(descriptor.BuildInstance.ProjectPath);
                protectedPaths.AddRange(descriptor.OwnedPaths);
                if (!ProjectBuildInstanceComparer.Instance.Equals(descriptor.BuildInstance, rootKey))
                {
                    var state = Path.GetDirectoryName(descriptor.ProducerContextPath)!;
                    protectedPaths.Add(Path.Combine(state, "types.tgz"));
                    protectedPaths.Add(Path.Combine(state, "package-ownership.json"));
                }
            }
            var output = request.Output with { ProtectedPaths = protectedPaths.Distinct(ProductionPaths.Comparer).ToImmutableArray() };
            output.Validate();
            var originated = ImmutableArray.CreateBuilder<OriginatedProjectContribution>();
            TypeGenerationContributionOrigin? rootOrigin = null;
            var stageStart = Stopwatch.GetTimestamp();
            foreach (var descriptor in selection)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var verified = (reader ?? new RootContributionArtifactReader()).ReadVerified(descriptor, request.ExpectedProducerVersion, cancellationToken);
                    var origin = Origin(descriptor.BuildInstance, verified.Decoded.Contribution.SourceProvenance);
                    originated.Add(new(origin, verified.Decoded.Contribution));
                    if (ProjectBuildInstanceComparer.Instance.Equals(descriptor.BuildInstance, rootKey)) { rootOrigin = origin; }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or ContributionArtifactException or TypeGenerationManifestException or ArgumentException)
                {
                    diagnostics.Add(Failure(error is TypeGenerationManifestException ? TypeGenDiagnosticCodes.InvalidManifest : TypeGenDiagnosticCodes.InvalidContributionArtifact,
                        $"Cannot consume selected carrier '{descriptor.CarrierPath}' and implementation '{descriptor.ImplementationAssemblyPath}': {error.Message}",
                        Origin(descriptor.BuildInstance, TypeGenerationSourceProvenance.Empty)));
                }
            }
            stageCompleted?.Invoke(RootPackageGenerationStage.ArtifactRead, Stopwatch.GetElapsedTime(stageStart));
            if (diagnostics.Count > 0) { return new(null, false, diagnostics.ToImmutable(), null); }
            ManifestArtifactDescriptor.Require(rootOrigin is not null, "The selected root contribution is unavailable.");
            stageStart = Stopwatch.GetTimestamp();
            var aggregate = TypeGenerationContributionAggregator.Aggregate(rootOrigin!, originated.ToImmutable(), request.ExtensionMetadata, cancellationToken);
            stageCompleted?.Invoke(RootPackageGenerationStage.Aggregation, Stopwatch.GetElapsedTime(stageStart));
            provenance = aggregate.Provenance;
            diagnostics.AddRange(aggregate.Diagnostics);
            if (aggregate.Model is null || aggregate.Diagnostics.Any(value => Escalated(value.Diagnostic)))
            {
                return new(null, false, diagnostics.ToImmutable(), provenance);
            }

            var contexts = new Dictionary<TypeGenDiagnostic, TypeGenerationBackendDiagnosticContext>(ReferenceEqualityComparer.Instance);
            stageStart = Stopwatch.GetTimestamp();
            var generated = backend is null
                ? new TypeGenerationPackageGenerator().GenerateWithContext(aggregate.Model, cancellationToken, (diagnostic, context) => contexts.Add(diagnostic, context))
                : backend(aggregate.Model, cancellationToken);
            stageCompleted?.Invoke(RootPackageGenerationStage.Backend, Stopwatch.GetElapsedTime(stageStart));
            foreach (var diagnostic in generated.Diagnostics)
            {
                diagnostics.Add(provenance.Associate(diagnostic, contexts.TryGetValue(diagnostic, out var context) ? context : null));
            }
            if (!generated.Succeeded || generated.Diagnostics.Any(Escalated)) { return new(null, false, diagnostics.ToImmutable(), provenance); }
            failureCode = TypeGenDiagnosticCodes.PackagePublication;
            stageStart = Stopwatch.GetTimestamp();
            var published = await (publisher ?? new RootPackagePublisher()).PublishAsync(output, generated.Package!, cancellationToken);
            stageCompleted?.Invoke(RootPackageGenerationStage.Publication, Stopwatch.GetElapsedTime(stageStart));
            return new(published.Path, published.Changed, diagnostics.ToImmutable(), provenance);
        }

        catch (Exception error) when (error is ContributionArtifactException or TypeGenerationManifestException or PackageOwnershipException
            or IOException or UnauthorizedAccessException or TypeGenerationPathException or BuildConfigurationException or ArgumentException)
        {
            var code = error is PackageOwnershipException ? TypeGenDiagnosticCodes.PackageOwnership :
                error is TypeGenerationManifestException ? TypeGenDiagnosticCodes.InvalidManifest : failureCode;
            diagnostics.Add(Failure(code, error.Message, fallback));
            return new(null, false, diagnostics.ToImmutable(), provenance);
        }
    }

    private bool Escalated(TypeGenDiagnostic diagnostic) =>
        diagnostic.Severity == TypeGenDiagnosticSeverity.Warning && warningsAsErrors?.Invoke(diagnostic.Code) == true;

    internal static TypeGenerationContributionOrigin Origin(ProjectBuildInstanceKey identity, TypeGenerationSourceProvenance sources) =>
        new(identity.ProjectPath, identity.TargetFramework, identity.Configuration, identity.Platform, identity.RuntimeIdentifier, identity.BuildVariantKey, sources);

    private static TypeGenerationAggregateDiagnostic Failure(string code, string message, TypeGenerationContributionOrigin origin) =>
        new(new(code, TypeGenDiagnosticSeverity.Error, message, null), new(origin, null), []);
}
