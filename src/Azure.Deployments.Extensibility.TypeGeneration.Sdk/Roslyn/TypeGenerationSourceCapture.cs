// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
using System.Collections.Immutable;
using Azure.Deployments.Extensibility.TypeGeneration.Diagnostics;
using Azure.Deployments.Extensibility.TypeGeneration.Semantics;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Azure.Deployments.Extensibility.TypeGeneration.Roslyn;
internal sealed class TypeGenerationSourceCapture(Compilation compilation, CancellationToken cancellationToken)
{
    private readonly Dictionary<SyntaxTree, TypeGenerationSourceFile> files = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<(SyntaxTree Tree, TextSpan Span), SourceLocation> spans = [];
    private readonly Dictionary<SourceLocation, Location> roslynLocations = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<SourceLocation, TypeGenerationSourceEntry> entries = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<TypeGenDiagnostic, ImmutableArray<SourceLocation>> related = new(ReferenceEqualityComparer.Instance);
    public bool IsLocal(Location location) => location.IsInSource && location.SourceTree is { } tree && compilation.ContainsSyntaxTree(tree);
    public bool IsLocal(SourceLocation? location) => location is not null && roslynLocations.TryGetValue(location, out var captured) && IsLocal(captured);
    public SourceLocation? Capture(Location location)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!location.IsInSource || location.SourceTree is not { } tree)
        {
            return null;
        }

        var key = (tree, location.SourceSpan);
        if (spans.TryGetValue(key, out var existing))
        {
            return existing;
        }

        if (!files.TryGetValue(tree, out var file))
        {
            var text = tree.GetText(cancellationToken);
            var algorithm = text.ChecksumAlgorithm switch
            {
                SourceHashAlgorithm.Sha1 => "sha1",
                SourceHashAlgorithm.Sha256 => "sha256",
                _ => null,
            };
            var checksum = algorithm is not null && text.Encoding is not null ? new TypeGenerationSourceChecksum(algorithm, TypeGenerationBytes.Hex(text.GetChecksum().AsSpan())) : null;
            files.Add(tree, file = new(tree.FilePath, checksum));
        }

        var source = new SourceLocation
        {
            FilePath = tree.FilePath,
            Start = key.SourceSpan.Start,
            Length = key.SourceSpan.Length
        };
        var physical = Range(tree.GetLineSpan(location.SourceSpan, cancellationToken));
        var mappedSpan = tree.GetMappedLineSpan(location.SourceSpan, cancellationToken);
        var mapped = mappedSpan.IsValid && tree.GetLineVisibility(location.SourceSpan.Start, cancellationToken) != LineVisibility.Hidden ? Range(mappedSpan) : null;
        if (mapped == physical)
        {
            mapped = null;
        }

        spans.Add(key, source);
        roslynLocations.Add(source, location);
        entries.Add(source, new(file, physical, mapped));
        return source;
    }

    public SourceLocation? PropertyType(IPropertySymbol property)
    {
        foreach (var syntax in property.DeclaringSyntaxReferences)
        {
            if (!compilation.ContainsSyntaxTree(syntax.SyntaxTree))
            {
                continue;
            }

            var type = syntax.GetSyntax(cancellationToken) switch
            {
                PropertyDeclarationSyntax declaration => declaration.Type,
                IndexerDeclarationSyntax declaration => declaration.Type,
                ParameterSyntax parameter => parameter.Type,
                _ => null,
            };
            if (type is not null)
            {
                return Capture(type.GetLocation());
            }
        }

        return null;
    }

    public SourceLocation? BaseReference(INamedTypeSymbol schema)
    {
        foreach (var syntax in schema.DeclaringSyntaxReferences)
        {
            if (!compilation.ContainsSyntaxTree(syntax.SyntaxTree) || syntax.GetSyntax(cancellationToken)is not TypeDeclarationSyntax { BaseList: { } list })
            {
                continue;
            }

            var model = compilation.GetSemanticModel(syntax.SyntaxTree);
            foreach (var entry in list.Types)
            {
                if (SymbolEqualityComparer.Default.Equals(model.GetTypeInfo(entry.Type, cancellationToken).Type, schema.BaseType))
                {
                    return Capture(entry.Type.GetLocation());
                }
            }
        }

        return null;
    }

    public void SetRelated(TypeGenDiagnostic diagnostic, IEnumerable<SourceLocation?> locations)
    {
        var values = locations.OfType<SourceLocation>().Where(location => !ReferenceEquals(location, diagnostic.SourceLocation)).Distinct<SourceLocation>(ReferenceEqualityComparer.Instance).ToImmutableArray();
        if (!values.IsEmpty)
        {
            related[diagnostic] = values;
        }
    }

    public ImmutableArray<SourceLocation> GetRelated(TypeGenDiagnostic diagnostic) => related.TryGetValue(diagnostic, out var values) ? values : [];
    public ImmutableArray<TypeGenerationLocalDiagnostic> LocalDiagnostics(IEnumerable<TypeGenDiagnostic> diagnostics) => diagnostics.Select(diagnostic => new TypeGenerationLocalDiagnostic(diagnostic, diagnostic.SourceLocation is { } source && IsLocal(source) ? roslynLocations[source] : null, GetRelated(diagnostic).Where(IsLocal).Select(source => roslynLocations[source]).ToImmutableArray())).ToImmutableArray();
    public TypeGenerationSourceProvenance Snapshot() => new(entries.ToImmutableDictionary<SourceLocation, TypeGenerationSourceEntry>(ReferenceEqualityComparer.Instance), related.ToImmutableDictionary<TypeGenDiagnostic, ImmutableArray<SourceLocation>>(ReferenceEqualityComparer.Instance));
    private static TypeGenerationSourceRange Range(FileLinePositionSpan span) => new(span.Path, span.StartLinePosition.Line + 1, span.StartLinePosition.Character + 1, span.EndLinePosition.Line + 1, span.EndLinePosition.Character + 1);
}
