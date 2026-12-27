// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Immutable;
using Azure.Deployments.Extensibility.TypeGeneration.Semantics;

namespace Azure.Deployments.Extensibility.TypeGeneration.Diagnostics;

internal sealed record TypeGenerationSourceChecksum(string Algorithm, string Value);

internal sealed class TypeGenerationSourceFile(string path, TypeGenerationSourceChecksum? checksum)
{
    public string Path { get; } = path;
    public TypeGenerationSourceChecksum? Checksum { get; } = checksum;
}

internal sealed record TypeGenerationSourceRange(
    string Path, int StartLine, int StartColumn, int EndLine, int EndColumn);

internal sealed record TypeGenerationSourceEntry(
    TypeGenerationSourceFile File,
    TypeGenerationSourceRange Physical,
    TypeGenerationSourceRange? Mapped);

internal sealed class TypeGenerationSourceProvenance(
    ImmutableDictionary<SourceLocation, TypeGenerationSourceEntry> locations,
    ImmutableDictionary<TypeGenDiagnostic, ImmutableArray<SourceLocation>> relatedLocations)
{
    public static TypeGenerationSourceProvenance Empty { get; } = new(
        ImmutableDictionary.Create<SourceLocation, TypeGenerationSourceEntry>(ReferenceEqualityComparer.Instance),
        ImmutableDictionary.Create<TypeGenDiagnostic, ImmutableArray<SourceLocation>>(ReferenceEqualityComparer.Instance));

    public IReadOnlyDictionary<SourceLocation, TypeGenerationSourceEntry> Locations { get; } = locations;

    public ImmutableArray<SourceLocation> GetRelatedLocations(TypeGenDiagnostic diagnostic) =>
        relatedLocations.TryGetValue(diagnostic, out var related) ? related : [];
}
