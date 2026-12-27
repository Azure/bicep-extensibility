// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Immutable;
using Azure.Deployments.Extensibility.TypeGeneration.Diagnostics;
using Azure.Deployments.Extensibility.TypeGeneration.Roslyn.Validation;

namespace Azure.Deployments.Extensibility.TypeGeneration.Semantics;

internal sealed class TypeGenerationContributionOrigin(string project, string? targetFramework, string? configuration,
    string? platform, string? runtimeIdentifier, string? variant, TypeGenerationSourceProvenance sources)
{
    public string Project { get; } = project;
    public string? TargetFramework { get; } = targetFramework;
    public string? Configuration { get; } = configuration;
    public string? Platform { get; } = platform;
    public string? RuntimeIdentifier { get; } = runtimeIdentifier;
    public string? Variant { get; } = variant;
    public TypeGenerationSourceProvenance Sources { get; } = sources;
    public string Display => TargetFramework is null ? Project :
        $"{Project} ({TargetFramework}, {Configuration}, {Platform}, RID={RuntimeIdentifier ?? "<none>"}, variant={Variant})";
}

internal sealed record OriginatedProjectContribution(TypeGenerationContributionOrigin Origin, TypeGenerationProjectContribution Contribution);
internal sealed record TypeGenerationDiagnosticOrigin(TypeGenerationContributionOrigin Origin, SourceLocation? Location, string? Subject = null);
internal sealed record TypeGenerationAggregateDiagnostic(TypeGenDiagnostic Diagnostic, TypeGenerationDiagnosticOrigin Primary,
    ImmutableArray<TypeGenerationDiagnosticOrigin> Related);

internal sealed class TypeGenerationAggregationProvenance(
    TypeGenerationContributionOrigin root, ImmutableArray<OriginatedProjectContribution> contributions)
{
    public TypeGenerationContributionOrigin Root { get; } = root;
    public ImmutableArray<OriginatedProjectContribution> Contributions { get; } = contributions;

    public TypeGenerationAggregateDiagnostic Associate(TypeGenDiagnostic diagnostic, TypeGenerationBackendDiagnosticContext? context = null)
    {
        if (context is not null)
        {
            var owners = Contributions.SelectMany(item => item.Contribution.ResourceTypes.Where(resource =>
                    resource.Name == context.ResourceName && !context.Versions.IsDefault &&
                    (context.Versions.IsEmpty ? resource.ApiVersions.IsEmpty : context.Versions.All(version => resource.ApiVersions.Contains(version, StringComparer.Ordinal))))
                .Select(resource => new TypeGenerationDiagnosticOrigin(item.Origin, diagnostic.SourceLocation ?? resource.SourceLocation ?? resource.Body?.SourceLocation, context.Path)))
                .ToImmutableArray();
            if (context.Configuration)
            {
                var candidate = Contributions.Single(item => ReferenceEquals(item.Origin, Root)).Contribution.ConfigurationCandidates.SingleOrDefault();
                return new(diagnostic, new(Root, diagnostic.SourceLocation ?? candidate?.SourceLocation, context.Path), []);
            }
            if (!owners.IsEmpty) { return new(diagnostic, owners[0], owners.Skip(1).ToImmutableArray()); }
        }
        var matches = Contributions.Where(item => diagnostic.SourceLocation is { } location && item.Origin.Sources.Locations.ContainsKey(location))
            .Select(item => new TypeGenerationDiagnosticOrigin(item.Origin, diagnostic.SourceLocation)).ToImmutableArray();
        return matches.IsEmpty
            ? new(diagnostic, new(Root, diagnostic.SourceLocation), [])
            : new(diagnostic, matches[0], matches.Skip(1).ToImmutableArray());
    }
}

internal sealed record TypeGenerationAggregationResult(ExtensionTypeSemanticModel? Model,
    TypeGenerationAggregationProvenance Provenance, ImmutableArray<TypeGenerationAggregateDiagnostic> Diagnostics);

internal static class TypeGenerationExtensionMetadataValidator
{
    public static ImmutableArray<TypeGenDiagnostic> Validate(ExtensionBuildMetadata metadata)
    {
        if (metadata is null) { throw new ArgumentNullException(nameof(metadata)); }
        var diagnostics = ImmutableArray.CreateBuilder<TypeGenDiagnostic>();
        if (string.IsNullOrWhiteSpace(metadata.Name))
        {
            diagnostics.Add(new(TypeGenDiagnosticCodes.InvalidExtensionName, TypeGenDiagnosticSeverity.Error, "The extension name is required.", null));
        }
        if (string.IsNullOrWhiteSpace(metadata.Version))
        {
            diagnostics.Add(new(TypeGenDiagnosticCodes.InvalidExtensionVersion, TypeGenDiagnosticSeverity.Error, "The extension version is required.", null));
        }
        return diagnostics.ToImmutable();
    }
}

internal static class TypeGenerationContributionAggregator
{
    public static TypeGenerationAggregationResult Aggregate(TypeGenerationContributionOrigin root,
        ImmutableArray<OriginatedProjectContribution> contributions, ExtensionBuildMetadata metadata,
        CancellationToken cancellationToken = default)
    {
        if (contributions.IsDefault || contributions.Any(value => value is null || value.Origin is null || value.Contribution is null))
        {
            throw new ArgumentException("Contributions and their origins must be initialized.", nameof(contributions));
        }
        var ordered = contributions.OrderBy(value => value.Origin, OriginComparer.Instance).ToImmutableArray();
        if (ordered.Count(value => ReferenceEquals(value.Origin, root)) != 1)
        {
            throw new ArgumentException("Exactly one contribution must belong to the explicit root origin.", nameof(root));
        }
        var provenance = new TypeGenerationAggregationProvenance(root, ordered);
        var diagnostics = ImmutableArray.CreateBuilder<TypeGenerationAggregateDiagnostic>();
        var resources = new List<(ResourceTypeDefinition Resource, TypeGenerationContributionOrigin Origin)>();
        foreach (var diagnostic in TypeGenerationExtensionMetadataValidator.Validate(metadata))
        {
            Add(diagnostic, root);
        }
        foreach (var item in ordered)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (item.Contribution.ResourceTypes.IsDefault || item.Contribution.ConfigurationCandidates.IsDefault)
            {
                Add(new(TypeGenDiagnosticCodes.InvalidSemanticModel, TypeGenDiagnosticSeverity.Error, "Contribution arrays must be initialized.", null), item.Origin);
                continue;
            }
            foreach (var resource in item.Contribution.ResourceTypes)
            {
                foreach (var diagnostic in PhaseOneModelValidator.ValidateResources([resource], cancellationToken))
                {
                    Add(diagnostic, item.Origin, subject: resource?.Name);
                }
                if (resource is not null && !string.IsNullOrWhiteSpace(resource.Name) && !resource.ApiVersions.IsDefault)
                {
                    resources.Add((resource, item.Origin));
                }
            }
            if (!ReferenceEquals(item.Origin, root))
            {
                foreach (var candidate in item.Contribution.ConfigurationCandidates)
                {
                    if (candidate is null)
                    {
                        Add(new(TypeGenDiagnosticCodes.InvalidSemanticModel, TypeGenDiagnosticSeverity.Error, "A configuration candidate cannot be null.", null), item.Origin);
                        continue;
                    }
                    Add(new(TypeGenDiagnosticCodes.IgnoredDependencyConfiguration, TypeGenDiagnosticSeverity.Warning,
                        $"Configuration '{candidate.DeclaringTypeName}' is ignored because only root '{root.Display}' owns extension configuration.",
                        candidate.SourceLocation), item.Origin, subject: candidate.DeclaringTypeName);
                }
            }
        }

        var registrations = resources.Select(value => new Registration(value.Resource, value.Origin)).ToArray();
        foreach (var conflict in TypeGenerationRegistrationValidator.FindConflicts(registrations,
            value => value.Resource.Name, value => value.Resource.ApiVersions, cancellationToken))
        {
            Group(TypeGenDiagnosticCodes.DuplicateResourceName, conflict.Message,
                conflict.Registrations.Select(value => new TypeGenerationDiagnosticOrigin(value.Origin, value.Resource.SourceLocation, value.Resource.Name)));
        }

        TypeDefinition? configuration = null;
        var candidates = ordered.Single(value => ReferenceEquals(value.Origin, root)).Contribution.ConfigurationCandidates;
        if (!candidates.IsDefault)
        {
            if (candidates.Length > 1)
            {
                Group(TypeGenDiagnosticCodes.MultipleConfigurations, "An extension can declare at most one configuration class.",
                    candidates.Where(candidate => candidate is not null).Select(candidate => new TypeGenerationDiagnosticOrigin(root, candidate.SourceLocation, candidate.DeclaringTypeName)));
            }
            else if (candidates.Length == 1)
            {
                var candidate = candidates[0];
                if (candidate is null || candidate.Diagnostics.IsDefault || candidate.Diagnostics.Any(diagnostic => diagnostic is null) ||
                    string.IsNullOrWhiteSpace(candidate.DeclaringTypeName))
                {
                    Add(new(TypeGenDiagnosticCodes.InvalidSemanticModel, TypeGenDiagnosticSeverity.Error, "Configuration outcome is not initialized.", null), root);
                }
                else
                {
                    foreach (var diagnostic in candidate.Diagnostics)
                    {
                        Add(diagnostic, root, root.Sources.GetRelatedLocations(diagnostic), candidate.DeclaringTypeName);
                    }
                    var failed = candidate.Diagnostics.Any(diagnostic => diagnostic.Severity == TypeGenDiagnosticSeverity.Error);
                    if (failed != (candidate.Schema is null))
                    {
                        Add(new(TypeGenDiagnosticCodes.InvalidSemanticModel, TypeGenDiagnosticSeverity.Error, "Configuration schema and diagnostic outcome disagree.", candidate.SourceLocation), root);
                    }
                    if (!failed && candidate.Schema is { } schema)
                    {
                        configuration = schema;
                        foreach (var diagnostic in PhaseOneModelValidator.ValidateConfiguration(schema, candidate.SourceLocation, cancellationToken))
                        {
                            Add(diagnostic, root, subject: candidate.DeclaringTypeName);
                        }
                    }
                }
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        ExtensionTypeSemanticModel? model = null;
        if (!diagnostics.Any(diagnostic => diagnostic.Diagnostic.Severity == TypeGenDiagnosticSeverity.Error))
        {
            model = new()
            {
                Name = metadata.Name, Version = metadata.Version, IsSingleton = metadata.IsSingleton,
                Configuration = configuration,
                ResourceTypes = resources.Select(value => value.Resource).OrderBy(value => value.Name, StringComparer.Ordinal)
                    .ThenBy(value => value.ApiVersions, VersionSequenceComparer.Instance).ToImmutableArray(),
            };
            foreach (var diagnostic in PhaseOneModelValidator.Validate(model, cancellationToken))
            {
                diagnostics.Add(provenance.Associate(diagnostic));
            }
            if (diagnostics.Any(diagnostic => diagnostic.Diagnostic.Severity == TypeGenDiagnosticSeverity.Error)) { model = null; }
        }
        return new(model, provenance, diagnostics.ToImmutable());

        void Add(TypeGenDiagnostic diagnostic, TypeGenerationContributionOrigin origin,
            ImmutableArray<SourceLocation> related = default, string? subject = null)
        {
            diagnostics.Add(new(diagnostic, new(origin, diagnostic.SourceLocation, subject),
                related.IsDefault ? [] : related.Select(location => new TypeGenerationDiagnosticOrigin(origin, location, subject)).ToImmutableArray()));
        }

        void Group(string code, string message, IEnumerable<TypeGenerationDiagnosticOrigin> origins)
        {
            var all = origins.ToArray();
            if (all.Length == 0) { Add(new(code, TypeGenDiagnosticSeverity.Error, message, null), root); return; }
            var primary = Array.FindIndex(all, value => value.Location is { } location && value.Origin.Sources.Locations.ContainsKey(location));
            if (primary < 0) { primary = 0; }
            diagnostics.Add(new(new(code, TypeGenDiagnosticSeverity.Error, message, all[primary].Location),
                all[primary], all.Where((_, index) => index != primary).ToImmutableArray()));
        }
    }

    private sealed record Registration(ResourceTypeDefinition Resource, TypeGenerationContributionOrigin Origin);

    private sealed class OriginComparer : IComparer<TypeGenerationContributionOrigin>
    {
        public static OriginComparer Instance { get; } = new();
        public int Compare(TypeGenerationContributionOrigin? left, TypeGenerationContributionOrigin? right)
        {
            if (ReferenceEquals(left, right)) { return 0; }
            if (left is null) { return -1; }
            if (right is null) { return 1; }
            var pathComparer = Path.DirectorySeparatorChar == '\\' ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var result = pathComparer.Compare(left.Project, right.Project);
            if (result != 0) { return result; }
            foreach (var pair in new[]
            {
                (left.TargetFramework, right.TargetFramework), (left.Configuration, right.Configuration),
                (left.Platform, right.Platform), (left.RuntimeIdentifier, right.RuntimeIdentifier), (left.Variant, right.Variant),
            })
            {
                result = StringComparer.Ordinal.Compare(pair.Item1, pair.Item2);
                if (result != 0) { return result; }
            }
            return StringComparer.Ordinal.Compare(left.Project, right.Project);
        }
    }

    internal sealed class VersionSequenceComparer : IComparer<ImmutableArray<string>>
    {
        public static VersionSequenceComparer Instance { get; } = new();
        public int Compare(ImmutableArray<string> left, ImmutableArray<string> right)
        {
            for (var index = 0; index < Math.Min(left.Length, right.Length); index++)
            {
                var result = StringComparer.Ordinal.Compare(left[index], right[index]);
                if (result != 0) { return result; }
            }
            return left.Length.CompareTo(right.Length);
        }
    }
}
