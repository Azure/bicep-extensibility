// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace Azure.Deployments.Extensibility.TypeGeneration.Diagnostics;
internal sealed record TypeGenerationLocalDiagnostic(TypeGenDiagnostic Diagnostic, Location? PrimaryLocation, ImmutableArray<Location> AdditionalLocations)
{
    public Diagnostic ToRoslynDiagnostic(Compilation compilation)
    {
        if (compilation is null)
        {
            throw new ArgumentNullException(nameof(compilation));
        }

        foreach (var location in AdditionalLocations.Prepend(PrimaryLocation).OfType<Location>())
        {
            if (location.SourceTree is { } tree && !compilation.ContainsSyntaxTree(tree))
            {
                throw new ArgumentException("Diagnostic locations must belong to the current compilation.", nameof(compilation));
            }
        }

        var severity = Diagnostic.Severity switch
        {
            TypeGenDiagnosticSeverity.Info => DiagnosticSeverity.Info,
            TypeGenDiagnosticSeverity.Warning => DiagnosticSeverity.Warning,
            TypeGenDiagnosticSeverity.Error => DiagnosticSeverity.Error,
            TypeGenDiagnosticSeverity.Hidden => DiagnosticSeverity.Hidden,
            _ => throw new ArgumentOutOfRangeException(nameof(Diagnostic), "Unsupported diagnostic severity."),
        };
        var descriptor = new DiagnosticDescriptor(Diagnostic.Code, "Type generation", "{0}", "TypeGeneration", severity, isEnabledByDefault: true);
        return Microsoft.CodeAnalysis.Diagnostic.Create(descriptor, PrimaryLocation ?? Location.None, AdditionalLocations, properties: null, messageArgs: [Diagnostic.Message]);
    }
}
