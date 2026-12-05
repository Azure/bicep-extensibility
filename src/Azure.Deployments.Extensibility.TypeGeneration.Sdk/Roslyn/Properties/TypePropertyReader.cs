// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Immutable;
using Azure.Bicep.Types.Concrete;
using Azure.Deployments.Extensibility.TypeGeneration.Diagnostics;
using Azure.Deployments.Extensibility.TypeGeneration.Semantics;
using Microsoft.CodeAnalysis;

namespace Azure.Deployments.Extensibility.TypeGeneration.Roslyn.Properties;

internal static class TypePropertyReader
{
    public static (string? Description, PropertyFlags Flags, bool IsSecure) Read(
        IPropertySymbol property,
        INamedTypeSymbol attributeType,
        SourceLocation? location,
        ImmutableArray<TypeGenDiagnostic>.Builder diagnostics,
        CancellationToken cancellationToken,
        TypeGenerationSourceCapture? sources = null)
    {
        AttributeData? annotation = null;
        for (var current = property; current is not null; current = current.OverriddenProperty)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var annotations = current.GetAttributes().Where(attribute =>
                SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, attributeType)).ToArray();
            if (annotations.Length > 1)
            {
                var locations = annotations.Select(attribute => attribute.ApplicationSyntaxReference is { } syntax
                    ? SourceLocationConverter.FromLocation(syntax.GetSyntax(cancellationToken).GetLocation(), sources)
                    : location).ToArray();
                var diagnostic = new TypeGenDiagnostic(TypeGenDiagnosticCodes.InvalidAuthoringAttribute, TypeGenDiagnosticSeverity.Error,
                    $"Property '{current.ToDisplayString()}' declares more than one TypeProperty attribute.", locations[0]);
                diagnostics.Add(diagnostic);
                sources?.SetRelated(diagnostic, locations);
                return (null, PropertyFlags.None, false);
            }
            annotation = annotations.SingleOrDefault();
            if (annotation is not null ||
                (current.OverriddenProperty is { } overridden &&
                    !PropertySignatureComparer.HaveSameSignature(current, overridden)))
            {
                break;
            }
        }

        if (annotation is null)
        {
            return (null, PropertyFlags.None, false);
        }

        if (annotation.AttributeConstructor is null || annotation.ConstructorArguments.Length != 3 ||
            !annotation.NamedArguments.IsEmpty ||
            annotation.ConstructorArguments.Any(argument => argument.Kind == TypedConstantKind.Error) ||
            annotation.ConstructorArguments[1].Value is not int ||
            annotation.ConstructorArguments[2].Value is not bool)
        {
            diagnostics.Add(new(TypeGenDiagnosticCodes.InvalidAuthoringAttribute, TypeGenDiagnosticSeverity.Error,
                $"Cannot interpret the TypeProperty arguments on '{property.ToDisplayString()}'. Resolve the attribute binding errors.",
                annotation.ApplicationSyntaxReference is { } invalidSyntax
                    ? SourceLocationConverter.FromLocation(invalidSyntax.GetSyntax(cancellationToken).GetLocation(), sources)
                    : location));
            return (null, PropertyFlags.None, false);
        }

        var description = annotation.ConstructorArguments[0].Value as string ?? string.Empty;
        var rawFlags = (ObjectTypePropertyFlags)(int)annotation.ConstructorArguments[1].Value!;
        var isSecure = (bool)annotation.ConstructorArguments[2].Value!;
        const ObjectTypePropertyFlags knownFlags = ObjectTypePropertyFlags.Required |
            ObjectTypePropertyFlags.ReadOnly | ObjectTypePropertyFlags.WriteOnly |
            ObjectTypePropertyFlags.DeployTimeConstant | ObjectTypePropertyFlags.Identifier;
        if ((rawFlags & ~knownFlags) != 0)
        {
            diagnostics.Add(new(TypeGenDiagnosticCodes.InvalidPropertyFlags, TypeGenDiagnosticSeverity.Error,
                $"Property '{property.Name}' uses unknown TypeProperty flag bits: {(int)(rawFlags & ~knownFlags)}.",
                annotation.ApplicationSyntaxReference is { } syntax
                    ? SourceLocationConverter.FromLocation(syntax.GetSyntax(cancellationToken).GetLocation(), sources)
                    : location));
        }

        var flags = PropertyFlags.None;
        if (rawFlags.HasFlag(ObjectTypePropertyFlags.Required))
        {
            flags |= PropertyFlags.Required;
        }
        if (rawFlags.HasFlag(ObjectTypePropertyFlags.ReadOnly))
        {
            flags |= PropertyFlags.ReadOnly;
        }
        if (rawFlags.HasFlag(ObjectTypePropertyFlags.WriteOnly))
        {
            flags |= PropertyFlags.WriteOnly;
        }
        if (rawFlags.HasFlag(ObjectTypePropertyFlags.DeployTimeConstant))
        {
            flags |= PropertyFlags.DeployTimeConstant;
        }
        if (rawFlags.HasFlag(ObjectTypePropertyFlags.Identifier))
        {
            flags |= PropertyFlags.Identifier;
        }

        return (description, flags, isSecure);
    }
}
