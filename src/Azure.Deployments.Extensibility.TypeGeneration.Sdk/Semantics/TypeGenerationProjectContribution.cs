// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Immutable;
using Azure.Deployments.Extensibility.TypeGeneration.Diagnostics;

namespace Azure.Deployments.Extensibility.TypeGeneration.Semantics;

internal sealed record TypeGenerationProjectContribution(
    ImmutableArray<ResourceTypeDefinition> ResourceTypes,
    ImmutableArray<TypeGenerationConfigurationCandidate> ConfigurationCandidates,
    TypeGenerationSourceProvenance SourceProvenance);

internal sealed record TypeGenerationConfigurationCandidate(
    string DeclaringTypeName,
    SourceLocation? SourceLocation,
    TypeDefinition? Schema,
    ImmutableArray<TypeGenDiagnostic> Diagnostics);

internal sealed record TypeGenerationContributionResult
{
    public TypeGenerationContributionResult(
        TypeGenerationProjectContribution? contribution,
        ImmutableArray<TypeGenDiagnostic> diagnostics)
    {
        if (diagnostics.IsDefault || diagnostics.Any(diagnostic => diagnostic is null))
        {
            throw new ArgumentException("Diagnostics must be initialized and cannot contain null entries.", nameof(diagnostics));
        }

        if (contribution is not null && diagnostics.Any(diagnostic => diagnostic.Severity == TypeGenDiagnosticSeverity.Error))
        {
            throw new ArgumentException("An error result cannot expose a partial contribution.", nameof(contribution));
        }

        Contribution = contribution;
        Diagnostics = diagnostics;
    }

    public TypeGenerationProjectContribution? Contribution { get; }

    public ImmutableArray<TypeGenDiagnostic> Diagnostics { get; }

    public ImmutableArray<TypeGenerationLocalDiagnostic> LocalDiagnostics { get; init; } = [];

    public TypeGenerationSourceProvenance SourceProvenance { get; init; } = TypeGenerationSourceProvenance.Empty;
}
