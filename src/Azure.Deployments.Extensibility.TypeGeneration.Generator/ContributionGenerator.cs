// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Text;
using Azure.Deployments.Extensibility.TypeGeneration.Diagnostics;
using Azure.Deployments.Extensibility.TypeGeneration.Manifest;
using Azure.Deployments.Extensibility.TypeGeneration.Roslyn;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

namespace Bicep.TypeGeneration.Generator;

[Generator(LanguageNames.CSharp)]
public sealed class ContributionGenerator : IIncrementalGenerator
{
    internal static string ProducerVersion => ReleaseInformation.Version;

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        context.RegisterSourceOutput(context.CompilationProvider.Combine(context.AnalyzerConfigOptionsProvider),
            static (production, input) => Generate(production, input.Left, input.Right.GlobalOptions));
    }

    private static void Generate(SourceProductionContext output, Compilation compilation, AnalyzerConfigOptions options)
    {
        var cancellation = output.CancellationToken;
        cancellation.ThrowIfCancellationRequested();
        var extraction = new TypeGenerationFrontend().ExtractContribution(compilation, cancellation);
        foreach (var diagnostic in extraction.LocalDiagnostics)
        {
            output.ReportDiagnostic(diagnostic.ToRoslynDiagnostic(compilation));
        }

        options.TryGetValue("build_property.BicepTypeGenerationFormalBuild", out var formal);
        if (string.IsNullOrEmpty(formal) || string.Equals(formal, "false", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        try
        {
            TypeGenerationManifestChecks.Require(string.Equals(formal, "true", StringComparison.OrdinalIgnoreCase),
                "/formalBuild", "The formal-build option must be true or false.");
            TypeGenerationManifestChecks.Require(options.TryGetValue("build_property.BicepTypeGenerationProducerContext", out var token),
                "/producerContext", "The formal producer context is missing. Restore the Build Package and rebuild.");
            var context = TypeGenerationBuildContext.Decode(token!, ReleaseInformation.Version, cancellation);
            if (extraction.Contribution is not { } contribution)
            {
                return;
            }
            ValidatePlatformMarker(compilation);
            var identity = compilation.Assembly.Identity;
            var payload = new TypeGenerationManifestCodec().EncodeForProduction(contribution,
                context.WithAssembly(identity.Name, identity.ToString()), ReleaseInformation.Version, cancellation);
            var carrier = TypeGenerationManifestCarrier.Write(payload, cancellation);
            cancellation.ThrowIfCancellationRequested();
            output.AddSource(TypeGenerationManifestCarrier.HintName, SourceText.From(carrier, new UTF8Encoding(false)));
        }
        catch (TypeGenerationManifestException error)
        {
            var descriptor = new DiagnosticDescriptor(TypeGenDiagnosticCodes.InvalidBuildConfiguration,
                "Type generation integration", "{0}", "TypeGeneration", DiagnosticSeverity.Error, isEnabledByDefault: true);
            output.ReportDiagnostic(Diagnostic.Create(descriptor, Location.None, error.Message));
        }
    }

    private static void ValidatePlatformMarker(Compilation compilation)
    {
        var marker = compilation.GetTypeByMetadataName("System.Reflection.AssemblyMetadataAttribute");
        var platformAttribute = compilation.GetTypeByMetadataName("System.Attribute");
        TypeGenerationManifestChecks.Require(marker is not null && platformAttribute is not null &&
            !SymbolEqualityComparer.Default.Equals(marker.ContainingAssembly, compilation.Assembly) &&
            SymbolEqualityComparer.Default.Equals(marker.BaseType, platformAttribute) &&
            SymbolEqualityComparer.Default.Equals(marker.ContainingAssembly, platformAttribute.ContainingAssembly) &&
            marker.InstanceConstructors.Any(constructor => constructor.DeclaredAccessibility == Accessibility.Public &&
                constructor.Parameters.Length == 2 && constructor.Parameters.All(parameter => parameter.Type.SpecialType == SpecialType.System_String)),
            "/assemblyMetadata", "The framework AssemblyMetadataAttribute with its two-string constructor must be available and not shadowed.");
    }
}
