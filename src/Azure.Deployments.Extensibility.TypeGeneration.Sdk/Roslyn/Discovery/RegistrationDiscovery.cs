// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Immutable;
using Azure.Deployments.Extensibility.TypeGeneration.Diagnostics;
using Azure.Deployments.Extensibility.TypeGeneration.Semantics;
using Microsoft.CodeAnalysis;

namespace Azure.Deployments.Extensibility.TypeGeneration.Roslyn.Discovery;

internal static class RegistrationDiscovery
{
    public static (ImmutableArray<ResourceRegistration> Resources, ImmutableArray<ConfigurationRegistration> Configurations) Discover(
        Compilation compilation,
        AuthoringSymbols symbols,
        ImmutableArray<TypeGenDiagnostic>.Builder diagnostics,
        CancellationToken cancellationToken,
        TypeGenerationSourceCapture? sources = null)
    {
        var resources = ImmutableArray.CreateBuilder<ResourceRegistration>();
        var configurations = ImmutableArray.CreateBuilder<ConfigurationRegistration>();
        foreach (var type in EnumerateTypes(compilation.Assembly.GlobalNamespace))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsPubliclyVisible(type))
            {
                continue;
            }

            var resourceAttributes = type.GetAttributes().Where(attribute =>
                SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, symbols.ResourceType)).ToArray();
            foreach (var resourceAttribute in resourceAttributes)
            {
                var location = GetLocation(type, resourceAttribute, cancellationToken, sources);
                if (resourceAttributes.Length > 1)
                {
                    diagnostics.Add(new(TypeGenDiagnosticCodes.InvalidAuthoringAttribute, TypeGenDiagnosticSeverity.Error,
                        $"Type '{type.ToDisplayString()}' declares more than one ResourceType attribute.", location));
                }
                else
                {
                    ReadResource(type, resourceAttribute, location, resources, diagnostics);
                }
            }

            var configurationAttributes = type.GetAttributes().Where(attribute =>
                SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, symbols.Configuration)).ToArray();
            if (configurationAttributes.Length > 0)
            {
                var errors = ImmutableArray.CreateBuilder<TypeGenDiagnostic>();
                foreach (var attribute in configurationAttributes)
                {
                    if (configurationAttributes.Length > 1 || attribute.AttributeConstructor is null ||
                        attribute.ConstructorArguments.Length != 0 || !attribute.NamedArguments.IsEmpty)
                    {
                        errors.Add(new(TypeGenDiagnosticCodes.InvalidAuthoringAttribute, TypeGenDiagnosticSeverity.Error,
                            $"Type '{type.ToDisplayString()}' has an invalid BicepConfiguration attribute.",
                            GetLocation(type, attribute, cancellationToken, sources)));
                    }
                }
                configurations.Add(new(type, GetLocation(type, configurationAttributes[0], cancellationToken, sources), errors.ToImmutable()));
            }
        }

        var orderedResources = resources.OrderBy(resource => resource.Name, StringComparer.Ordinal)
            .ThenBy(resource => resource.Schema.ToDisplayString(), StringComparer.Ordinal)
            .ToImmutableArray();
        TypeGenerationRegistrationValidator.Validate(orderedResources,
            resource => resource.Name, resource => resource.ApiVersions,
            (resource, message, related) =>
            {
                var diagnostic = new TypeGenDiagnostic(TypeGenDiagnosticCodes.DuplicateResourceName,
                    TypeGenDiagnosticSeverity.Error, message, resource.SourceLocation);
                diagnostics.Add(diagnostic);
                sources?.SetRelated(diagnostic, related.Select(other => other.SourceLocation));
            }, cancellationToken);

        var orderedConfigurations = configurations.OrderBy(
            configuration => configuration.Schema.ToDisplayString(), StringComparer.Ordinal).ToImmutableArray();
        return (orderedResources, orderedConfigurations);
    }

    private static void ReadResource(
        INamedTypeSymbol type,
        AttributeData attribute,
        SourceLocation? location,
        ImmutableArray<ResourceRegistration>.Builder resources,
        ImmutableArray<TypeGenDiagnostic>.Builder diagnostics)
    {
        if (attribute.AttributeConstructor is null || attribute.ConstructorArguments.Length != 2 ||
            attribute.ConstructorArguments.Any(argument => argument.Kind == TypedConstantKind.Error) ||
            attribute.NamedArguments.Any(argument => argument.Key != "ApiVersions"))
        {
            diagnostics.Add(new(TypeGenDiagnosticCodes.InvalidAuthoringAttribute, TypeGenDiagnosticSeverity.Error,
                $"Cannot interpret the ResourceType arguments on '{type.ToDisplayString()}'. Resolve the attribute binding errors.", location));
            return;
        }

        var name = attribute.ConstructorArguments[0].Value as string;
        if (string.IsNullOrWhiteSpace(name))
        {
            diagnostics.Add(new(TypeGenDiagnosticCodes.InvalidResourceName, TypeGenDiagnosticSeverity.Error,
                "The public resource name cannot be null, empty, or whitespace.", location));
        }

        var legacyVersion = attribute.ConstructorArguments[1].Value as string;
        var versions = ImmutableArray.CreateBuilder<string>();
        var namedArray = attribute.NamedArguments.FirstOrDefault(argument => argument.Key == "ApiVersions");
        if (namedArray.Key is not null)
        {
            if (namedArray.Value.Kind != TypedConstantKind.Array || namedArray.Value.IsNull)
            {
                diagnostics.Add(new(TypeGenDiagnosticCodes.InvalidApiVersions, TypeGenDiagnosticSeverity.Error,
                    "ApiVersions must be a non-null constant string array. Use an empty array for an unversioned resource.", location));
            }
            else
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var element in namedArray.Value.Values)
                {
                    if (element.Value is not string version || string.IsNullOrWhiteSpace(version))
                    {
                        diagnostics.Add(new(TypeGenDiagnosticCodes.InvalidApiVersions, TypeGenDiagnosticSeverity.Error,
                            "API version labels cannot be null, empty, or whitespace.", location));
                        continue;
                    }

                    if (!seen.Add(version))
                    {
                        diagnostics.Add(new(TypeGenDiagnosticCodes.InvalidApiVersions, TypeGenDiagnosticSeverity.Error,
                            $"API version '{version}' is listed more than once.", location));
                    }

                    versions.Add(version);
                }
            }
        }

        if (legacyVersion is not null)
        {
            if (namedArray.Key is not null && namedArray.Value.Kind == TypedConstantKind.Array &&
                !namedArray.Value.IsNull && !namedArray.Value.Values.IsEmpty)
            {
                diagnostics.Add(new(TypeGenDiagnosticCodes.ConflictingApiVersions, TypeGenDiagnosticSeverity.Error,
                    "Use either the legacy apiVersion parameter or a non-empty ApiVersions array, not both.", location));
            }

            if (string.IsNullOrWhiteSpace(legacyVersion))
            {
                diagnostics.Add(new(TypeGenDiagnosticCodes.InvalidApiVersions, TypeGenDiagnosticSeverity.Error,
                    "The legacy apiVersion label cannot be empty or whitespace.", location));
            }
            else if (versions.Count == 0)
            {
                versions.Add(legacyVersion);
            }
        }

        if (name is not null && !string.IsNullOrWhiteSpace(name))
        {
            resources.Add(new(name, versions.ToImmutable(), type, location));
        }
    }

    private static SourceLocation? GetLocation(
        INamedTypeSymbol type,
        AttributeData attribute,
        CancellationToken cancellationToken,
        TypeGenerationSourceCapture? sources)
    {
        if (attribute.ApplicationSyntaxReference is { } syntax &&
            type.DeclaringSyntaxReferences.Any(declaration => declaration.SyntaxTree == syntax.SyntaxTree &&
                declaration.Span.Contains(syntax.Span)))
        {
            return SourceLocationConverter.FromLocation(syntax.GetSyntax(cancellationToken).GetLocation(), sources);
        }

        return SourceLocationConverter.FromSymbol(type, sources);
    }

    private static bool IsPubliclyVisible(INamedTypeSymbol type)
    {
        for (var current = type; current is not null; current = current.ContainingType)
        {
            if (current.DeclaredAccessibility != Accessibility.Public)
            {
                return false;
            }
        }

        return true;
    }

    private static IEnumerable<INamedTypeSymbol> EnumerateTypes(INamespaceOrTypeSymbol container)
    {
        foreach (var member in container.GetMembers().OrderBy(member => member.MetadataName, StringComparer.Ordinal))
        {
            if (member is INamespaceSymbol space)
            {
                foreach (var nested in EnumerateTypes(space))
                {
                    yield return nested;
                }
            }
            else if (member is INamedTypeSymbol type)
            {
                yield return type;
                foreach (var nested in EnumerateTypes(type))
                {
                    yield return nested;
                }
            }
        }
    }
}
