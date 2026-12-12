// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
using System.Collections.Immutable;
using Azure.Deployments.Extensibility.TypeGeneration.Diagnostics;
using Microsoft.CodeAnalysis;

namespace Azure.Deployments.Extensibility.TypeGeneration.Roslyn.Properties;
internal static class EffectivePropertyCollector
{
    public static ImmutableArray<EffectiveProperty> Collect(INamedTypeSymbol schema, AuthoringSymbols symbols, ImmutableArray<TypeGenDiagnostic>.Builder diagnostics, CancellationToken cancellationToken = default, TypeGenerationSourceCapture? sources = null, Action<TypeGenDiagnostic, IPropertySymbol?>? report = null)
    {
        var properties = ImmutableArray.CreateBuilder<EffectiveProperty>();
        var hidingProperties = new List<IPropertySymbol>();
        for (var current = schema; current is not null; current = current.BaseType)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (current.TypeKind == TypeKind.Error)
            {
                var diagnostic = new TypeGenDiagnostic(TypeGenDiagnosticCodes.UnsupportedType, TypeGenDiagnosticSeverity.Error, $"Schema '{schema.ToDisplayString()}' has an unresolved base type '{current.ToDisplayString()}'.", SourceLocationConverter.FromSymbol(schema, sources));
                diagnostics.Add(diagnostic);
                report?.Invoke(diagnostic, null);
                break;
            }

            IEnumerable<IPropertySymbol> members = current.GetMembers().OfType<IPropertySymbol>();
            if (current.DeclaringSyntaxReferences.Length > 1)
            {
                // Partial declarations have no cross-file source order; choose paths without reordering within a file.
                members = members.OrderBy(property => SourceLocationConverter.FromSymbol(property, sources)?.FilePath ?? string.Empty, StringComparer.Ordinal).ThenBy(property => SourceLocationConverter.FromSymbol(property, sources)?.Start ?? -1);
            }

            foreach (var property in members)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (property.IsStatic || (!SymbolEqualityComparer.Default.Equals(current, schema) && property.DeclaredAccessibility == Accessibility.Private))
                {
                    continue;
                }

                if (hidingProperties.Any(derived => !SymbolEqualityComparer.Default.Equals(derived.ContainingType, property.ContainingType) && PropertySignatureComparer.HaveSameSignature(derived, property)))
                {
                    continue;
                }

                hidingProperties.Add(property);
                if (property.DeclaredAccessibility != Accessibility.Public)
                {
                    continue;
                }

                var location = SourceLocationConverter.FromSymbol(property, sources);
                if (property.IsIndexer)
                {
                    var diagnostic = new TypeGenDiagnostic(TypeGenDiagnosticCodes.UnsupportedIndexer, TypeGenDiagnosticSeverity.Error, $"Indexer '{property.Name}' cannot be exported as an object property.", location);
                    diagnostics.Add(diagnostic);
                    report?.Invoke(diagnostic, property);
                    continue;
                }

                var start = diagnostics.Count;
                var metadata = TypePropertyReader.Read(property, symbols.TypeProperty, location, diagnostics, cancellationToken, sources);
                for (var index = start; index < diagnostics.Count; index++)
                {
                    report?.Invoke(diagnostics[index], property);
                }

                properties.Add(new(property, PublicName(property), metadata.Description, metadata.Flags, metadata.IsSecure, location));
            }
        }

        foreach (var group in properties.GroupBy(property => property.Name, StringComparer.Ordinal).Where(group => group.Count() > 1))
        {
            foreach (var property in group)
            {
                var diagnostic = new TypeGenDiagnostic(TypeGenDiagnosticCodes.DuplicatePropertyName, TypeGenDiagnosticSeverity.Error, $"Multiple effective properties export the name '{property.Name}'. Rename the conflicting CLR properties.", property.SourceLocation);
                diagnostics.Add(diagnostic);
                sources?.SetRelated(diagnostic, group.Select(other => other.SourceLocation));
                report?.Invoke(diagnostic, property.Symbol);
            }
        }

        return properties.ToImmutable();
    }

    internal static string PublicName(IPropertySymbol property) => $"{property.Name.Substring(0, 1).ToLowerInvariant()}{property.Name.Substring(1)}";
}
