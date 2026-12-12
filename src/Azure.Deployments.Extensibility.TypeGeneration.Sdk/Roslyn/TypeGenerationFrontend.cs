// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Immutable;
using Azure.Deployments.Extensibility.TypeGeneration.Diagnostics;
using Azure.Deployments.Extensibility.TypeGeneration.Roslyn.Discovery;
using Azure.Deployments.Extensibility.TypeGeneration.Roslyn.Types;
using Azure.Deployments.Extensibility.TypeGeneration.Roslyn.Validation;
using Azure.Deployments.Extensibility.TypeGeneration.Semantics;
using Microsoft.CodeAnalysis;

namespace Azure.Deployments.Extensibility.TypeGeneration.Roslyn;

public sealed class TypeGenerationFrontend : ITypeGenerationFrontend
{
    public TypeGenerationResult Build(
        Compilation compilation,
        ExtensionBuildMetadata metadata,
        CancellationToken cancellationToken = default)
    {
        var sources = new TypeGenerationSourceCapture(compilation, cancellationToken);
        var input = FrontendInputValidator.Validate(compilation, metadata, cancellationToken, sources);
        if (input.Symbols is null)
        {
            return new(null, input.Diagnostics) { SourceProvenance = sources.Snapshot() };
        }

        var extraction = ExtractCore(compilation, input.Symbols, cancellationToken, sources);
        var diagnostics = input.Diagnostics.AddRange(extraction.Result.Diagnostics).ToBuilder();
        // The standalone API retains its whole-compilation diagnostic policy, including unselected candidates.
        foreach (var candidate in extraction.Configurations)
        {
            diagnostics.AddRange(candidate.Diagnostics);
            if (extraction.Configurations.Length > 1)
            {
                var diagnostic = new TypeGenDiagnostic(TypeGenDiagnosticCodes.MultipleConfigurations, TypeGenDiagnosticSeverity.Error,
                    "An extension can declare at most one configuration class.", candidate.SourceLocation);
                diagnostics.Add(diagnostic);
                sources.SetRelated(diagnostic, extraction.Configurations.Select(other => other.SourceLocation));
            }
        }
        if (extraction.Result.Contribution is not { } contribution || HasErrors(diagnostics))
        {
            return CreateResult(null, diagnostics, sources);
        }

        var origin = new TypeGenerationContributionOrigin(compilation.AssemblyName ?? "<compilation>", null, null, null, null, null, sources.Snapshot());
        var aggregate = TypeGenerationContributionAggregator.Aggregate(origin, [new(origin, contribution)], metadata, cancellationToken);
        foreach (var group in aggregate.Diagnostics)
        {
            if (!diagnostics.Any(diagnostic => ReferenceEquals(diagnostic, group.Diagnostic)))
            {
                diagnostics.Add(group.Diagnostic);
            }
            sources.SetRelated(group.Diagnostic, group.Related.Select(value => value.Location));
        }
        return CreateResult(aggregate.Model, diagnostics, sources);
    }

    internal TypeGenerationContributionResult ExtractContribution(
        Compilation compilation,
        CancellationToken cancellationToken = default)
    {
        var sources = new TypeGenerationSourceCapture(compilation, cancellationToken);
        var input = FrontendInputValidator.ResolveAuthoringSymbols(compilation, required: false, cancellationToken);
        if (input.Symbols is null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var provenance = sources.Snapshot();
            return new(input.Diagnostics.IsEmpty ? new([], [], provenance) : null, input.Diagnostics)
            {
                SourceProvenance = provenance,
                LocalDiagnostics = sources.LocalDiagnostics(input.Diagnostics),
            };
        }
        return ExtractCore(compilation, input.Symbols, cancellationToken, sources).Result;
    }

    private static (TypeGenerationContributionResult Result, ImmutableArray<TypeGenerationConfigurationCandidate> Configurations) ExtractCore(
        Compilation compilation,
        AuthoringSymbols symbols,
        CancellationToken cancellationToken,
        TypeGenerationSourceCapture sources)
    {
        var diagnostics = ImmutableArray.CreateBuilder<TypeGenDiagnostic>();
        var registrations = RegistrationDiscovery.Discover(compilation, symbols, diagnostics, cancellationToken, sources);
        var mapper = new TypeMapper(compilation, symbols, diagnostics, cancellationToken, sources);
        var resources = registrations.Resources.Select(resource =>
            (Registration: resource, Plan: mapper.ValidateRoot(resource.Schema, resource.SourceLocation, resource.Name))).ToArray();
        cancellationToken.ThrowIfCancellationRequested();
        ImmutableArray<ResourceTypeDefinition> resourceTypes = HasErrors(diagnostics) ? [] : resources.Select(resource => new ResourceTypeDefinition
        {
            Name = resource.Registration.Name,
            ApiVersions = resource.Registration.ApiVersions,
            ReadableScopes = ResourceScope.All,
            WritableScopes = ResourceScope.All,
            Body = mapper.Build(resource.Plan),
            ResourceFunctions = [],
            SourceLocation = resource.Registration.SourceLocation,
        }).ToImmutableArray();
        if (!HasErrors(diagnostics))
        {
            diagnostics.AddRange(PhaseOneModelValidator.ValidateResources(resourceTypes, cancellationToken));
        }

        // Keep only successful mapping caches; a failed candidate cannot affect the next candidate or a resource.
        var sharedMapper = HasErrors(diagnostics)
            ? new TypeMapper(compilation, symbols, ImmutableArray.CreateBuilder<TypeGenDiagnostic>(), cancellationToken, sources)
            : mapper;
        var candidates = ImmutableArray.CreateBuilder<TypeGenerationConfigurationCandidate>();
        foreach (var registration in registrations.Configurations)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var candidateDiagnostics = registration.Diagnostics.ToBuilder();
            var candidateMapper = sharedMapper.Fork(candidateDiagnostics);
            var plan = candidateMapper.ValidateRoot(registration.Schema, registration.SourceLocation,
                registration.Schema.ToDisplayString(), configuration: true);
            TypeDefinition? schema = null;
            if (!HasErrors(candidateDiagnostics))
            {
                schema = candidateMapper.Build(plan);
                candidateDiagnostics.AddRange(PhaseOneModelValidator.ValidateConfiguration(schema, registration.SourceLocation, cancellationToken));
            }
            if (HasErrors(candidateDiagnostics))
            {
                schema = null;
            }
            else
            {
                sharedMapper = candidateMapper;
            }
            candidates.Add(new(registration.Schema.ToDisplayString(), registration.SourceLocation, schema, OrderDiagnostics(candidateDiagnostics)));
        }

        cancellationToken.ThrowIfCancellationRequested();
        var configurations = candidates.ToImmutable();
        var ordered = OrderDiagnostics(diagnostics);
        var provenance = sources.Snapshot();
        return (new(HasErrors(diagnostics) ? null : new(resourceTypes, configurations, provenance), ordered)
        {
            SourceProvenance = provenance,
            LocalDiagnostics = sources.LocalDiagnostics(ordered),
        }, configurations);
    }

    private static bool HasErrors(IEnumerable<TypeGenDiagnostic> diagnostics) =>
        diagnostics.Any(diagnostic => diagnostic.Severity == TypeGenDiagnosticSeverity.Error);

    private static TypeGenerationResult CreateResult(
        ExtensionTypeSemanticModel? model,
        ImmutableArray<TypeGenDiagnostic>.Builder diagnostics,
        TypeGenerationSourceCapture sources)
        => new(HasErrors(diagnostics) ? null : model, OrderDiagnostics(diagnostics)) { SourceProvenance = sources.Snapshot() };

    private static ImmutableArray<TypeGenDiagnostic> OrderDiagnostics(IEnumerable<TypeGenDiagnostic> diagnostics) =>
        diagnostics.OrderBy(diagnostic => diagnostic.SourceLocation?.FilePath ?? string.Empty, StringComparer.Ordinal)
                .ThenBy(diagnostic => diagnostic.SourceLocation?.Start ?? -1)
                .ThenBy(diagnostic => diagnostic.Code, StringComparer.Ordinal)
                .ThenBy(diagnostic => diagnostic.Message, StringComparer.Ordinal)
                .ToImmutableArray();
}
