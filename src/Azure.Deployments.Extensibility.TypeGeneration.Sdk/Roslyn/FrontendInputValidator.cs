// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
using System.Collections.Immutable;
using System.Globalization;
using Azure.Deployments.Extensibility.TypeGeneration.Attributes;
using Azure.Deployments.Extensibility.TypeGeneration.Diagnostics;
using Microsoft.CodeAnalysis;

namespace Azure.Deployments.Extensibility.TypeGeneration.Roslyn;
internal static class FrontendInputValidator
{
    private const string SdkAssemblyName = "Azure.Deployments.Extensibility.TypeGeneration.Sdk";
    private const string AttributeNamespace = "Azure.Deployments.Extensibility.TypeGeneration.Attributes";
    public static (AuthoringSymbols? Symbols, ImmutableArray<TypeGenDiagnostic> Diagnostics) Validate(Compilation compilation, ExtensionBuildMetadata metadata, CancellationToken cancellationToken = default, TypeGenerationSourceCapture? sources = null)
    {
        if (compilation is null)
        {
            throw new ArgumentNullException(nameof(compilation));
        }

        if (metadata is null)
        {
            throw new ArgumentNullException(nameof(metadata));
        }

        cancellationToken.ThrowIfCancellationRequested();
        var diagnostics = ImmutableArray.CreateBuilder<TypeGenDiagnostic>();
        if (string.IsNullOrWhiteSpace(metadata.Name))
        {
            diagnostics.Add(new(TypeGenDiagnosticCodes.InvalidExtensionName, TypeGenDiagnosticSeverity.Error, "The extension name is required.", null));
        }

        if (string.IsNullOrWhiteSpace(metadata.Version))
        {
            diagnostics.Add(new(TypeGenDiagnosticCodes.InvalidExtensionVersion, TypeGenDiagnosticSeverity.Error, "The extension version is required.", null));
        }

        var compilerDiagnostics = compilation.GetDiagnostics(cancellationToken).Where(diagnostic => diagnostic.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning).OrderBy(diagnostic => diagnostic.Location.SourceTree?.FilePath ?? string.Empty, StringComparer.Ordinal).ThenBy(diagnostic => diagnostic.Location.SourceSpan.Start).ThenBy(diagnostic => diagnostic.Id, StringComparer.Ordinal).ThenBy(diagnostic => diagnostic.GetMessage(CultureInfo.InvariantCulture), StringComparer.Ordinal).ToArray();
        foreach (var diagnostic in compilerDiagnostics)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var converted = new TypeGenDiagnostic(TypeGenDiagnosticCodes.CSharpCompilation, diagnostic.Severity == DiagnosticSeverity.Error ? TypeGenDiagnosticSeverity.Error : TypeGenDiagnosticSeverity.Warning, $"{diagnostic.Id}: {diagnostic.GetMessage(CultureInfo.InvariantCulture)}", SourceLocationConverter.FromLocation(diagnostic.Location, sources));
            diagnostics.Add(converted);
            sources?.SetRelated(converted, diagnostic.AdditionalLocations.Select(location => SourceLocationConverter.FromLocation(location, sources)));
        }

        if (compilerDiagnostics.Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error))
        {
            return (null, diagnostics.ToImmutable());
        }

        var contract = ResolveAuthoringSymbols(compilation, required: true, cancellationToken);
        diagnostics.AddRange(contract.Diagnostics);
        return (diagnostics.Any(diagnostic => diagnostic.Severity == TypeGenDiagnosticSeverity.Error) ? null : contract.Symbols, diagnostics.ToImmutable());
    }

    internal static (AuthoringSymbols? Symbols, ImmutableArray<TypeGenDiagnostic> Diagnostics) ResolveAuthoringSymbols(Compilation compilation, bool required, CancellationToken cancellationToken)
    {
        if (compilation is null)
        {
            throw new ArgumentNullException(nameof(compilation));
        }

        cancellationToken.ThrowIfCancellationRequested();
        var assemblies = compilation.SourceModule.ReferencedAssemblySymbols.Append(compilation.Assembly).Where(assembly => assembly.Identity.Name == SdkAssemblyName).Distinct<IAssemblySymbol>(SymbolEqualityComparer.Default).ToArray();
        if (assemblies.Length == 0 && !required)
        {
            return (null, []);
        }

        if (assemblies.Length != 1)
        {
            return Failure(assemblies.Length == 0 ? "The authoring SDK is missing." : "The authoring SDK is ambiguous: multiple assembly identities are referenced.");
        }

        var missing = new List<string>();
        var resource = ResolveType(compilation, $"{AttributeNamespace}.{nameof(ResourceTypeAttribute)}", SdkAssemblyName, TypeKind.Class, missing);
        var property = ResolveType(compilation, $"{AttributeNamespace}.{nameof(TypePropertyAttribute)}", SdkAssemblyName, TypeKind.Class, missing);
        var configuration = ResolveType(compilation, $"{AttributeNamespace}.{nameof(BicepConfigurationAttribute)}", SdkAssemblyName, TypeKind.Class, missing);
        var flags = ResolveType(compilation, "Azure.Bicep.Types.Concrete.ObjectTypePropertyFlags", "Azure.Bicep.Types", TypeKind.Enum, missing);
        cancellationToken.ThrowIfCancellationRequested();
        if (resource is null || property is null || configuration is null || flags is null)
        {
            return Failure($"Cannot resolve unambiguous authoring types from their expected assemblies: {string.Join(", ", missing)}.");
        }

        var text = compilation.GetSpecialType(SpecialType.System_String);
        var boolean = compilation.GetSpecialType(SpecialType.System_Boolean);
        var attribute = compilation.GetTypeByMetadataName("System.Attribute");
        var versionProperties = resource.GetMembers(nameof(ResourceTypeAttribute.ApiVersions)).OfType<IPropertySymbol>().Where(member => !member.IsStatic && member.DeclaredAccessibility == Accessibility.Public).ToArray();
        var versionArray = versionProperties.Length == 1 ? versionProperties[0] : null;
        if (!IsAttribute(resource) || !IsAttribute(property) || !IsAttribute(configuration) || !HasConstructor(resource, text, text) || !HasConstructor(property, text, flags, boolean) || !HasConstructor(configuration) || !HasProperty(resource, nameof(ResourceTypeAttribute.Name), text) || !HasProperty(resource, nameof(ResourceTypeAttribute.ApiVersion), text) || versionArray?.Type is not IArrayTypeSymbol { Rank: 1, IsSZArray: true, ElementType.SpecialType: SpecialType.System_String } || versionArray.SetMethod?.DeclaredAccessibility != Accessibility.Public || !HasProperty(property, nameof(TypePropertyAttribute.Description), text) || !HasProperty(property, nameof(TypePropertyAttribute.Flags), flags) || !HasProperty(property, nameof(TypePropertyAttribute.IsSecure), boolean) || flags.EnumUnderlyingType?.SpecialType != SpecialType.System_Int32 || !new[]
        {
            ("None", 0),
            ("Required", 1),
            ("ReadOnly", 2),
            ("WriteOnly", 4),
            ("DeployTimeConstant", 8),
            ("Identifier", 16)
        }.All(pair => flags.GetMembers(pair.Item1).OfType<IFieldSymbol>().Any(field => field.ConstantValue is int value && value == pair.Item2)))
        {
            return Failure($"The authoring contract in '{assemblies[0].Identity}' is incompatible with the supported attribute signatures and flags.");
        }

        return (new AuthoringSymbols(resource, property, configuration, flags), []);
        bool IsAttribute(INamedTypeSymbol type) => type.DeclaredAccessibility == Accessibility.Public && SymbolEqualityComparer.Default.Equals(type.BaseType, attribute);
        static bool HasConstructor(INamedTypeSymbol type, params ITypeSymbol[] parameters) => type.InstanceConstructors.Any(constructor => constructor.DeclaredAccessibility == Accessibility.Public && constructor.Parameters.Length == parameters.Length && constructor.Parameters.Zip(parameters, (parameter, expected) => SymbolEqualityComparer.Default.Equals(parameter.Type, expected)).All(matches => matches));
        static bool HasProperty(INamedTypeSymbol type, string name, ITypeSymbol expected) => type.GetMembers(name).OfType<IPropertySymbol>().Any(member => !member.IsStatic && member.GetMethod?.DeclaredAccessibility == Accessibility.Public && SymbolEqualityComparer.Default.Equals(member.Type, expected));
        static (AuthoringSymbols? , ImmutableArray<TypeGenDiagnostic>) Failure(string reason) => (null, [new(TypeGenDiagnosticCodes.InvalidAuthoringSdk, TypeGenDiagnosticSeverity.Error, $"{reason} Reference {SdkAssemblyName} and its compatible Azure.Bicep.Types dependency.", null)]);
    }

    private static INamedTypeSymbol? ResolveType(Compilation compilation, string metadataName, string assemblyName, TypeKind kind, List<string> missing)
    {
        var symbol = compilation.GetTypeByMetadataName(metadataName);
        if (symbol is null || symbol.TypeKind != kind || symbol.ContainingAssembly.Identity.Name != assemblyName)
        {
            missing.Add(metadataName);
            return null;
        }

        return symbol;
    }
}
