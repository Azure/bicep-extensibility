// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Text;
using Azure.Deployments.Extensibility.TypeGeneration.Backend.Validation;
using Azure.Deployments.Extensibility.TypeGeneration.Diagnostics;
using Azure.Deployments.Extensibility.TypeGeneration.Roslyn;
using Azure.Deployments.Extensibility.TypeGeneration.Semantics;
using Azure.Deployments.Extensibility.TypeGeneration.Tests.Support;
using Azure.Deployments.Extensibility.TypeGeneration.Tool;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Xunit;

namespace Azure.Deployments.Extensibility.TypeGeneration.Tests.Unit.Roslyn;

[Trait("Category", "Unit")]
public class SourceLocationTests
{
    private const string Import = "using Azure.Deployments.Extensibility.TypeGeneration.Attributes;\n";

    [Fact]
    public void CompilerLocation_UsesUtf16NotBytesOrUnicodeScalarCount()
    {
        const string source = "// \U0001F9EA\npublic class Model { public Missing Value { get; set; } }";
        var result = FrontendInputValidator.Validate(
            RoslynCompilationFactory.Create(source, "unicode.cs"),
            new("Contoso", "1.2"));
        var diagnostic = Assert.Single(result.Diagnostics,
            diagnostic => diagnostic.Message.StartsWith("CS0246:", StringComparison.Ordinal));
        var location = Assert.IsType<SourceLocation>(diagnostic.SourceLocation);

        Assert.Equal("unicode.cs", location.FilePath);
        Assert.Equal(source.IndexOf("Missing", StringComparison.Ordinal), location.Start);
        Assert.Equal("Missing".Length, location.Length);
        Assert.NotEqual(Encoding.UTF8.GetByteCount(source.AsSpan(0, location.Start)), location.Start);
        Assert.NotEqual(source[..location.Start].EnumerateRunes().Count(), location.Start);
    }

    [Fact]
    public void LineDirectives_DoNotReplaceTheOriginalFileOrOffset()
    {
        const string source = "#line 200 \"mapped.cs\"\npublic class Model { public Missing Value { get; set; } }";
        var compilation = RoslynCompilationFactory.Create(source, "original.cs");
        var compilerDiagnostic = Assert.Single(compilation.GetDiagnostics(),
            diagnostic => diagnostic.Id == "CS0246");
        var location = SourceLocationConverter.FromLocation(compilerDiagnostic.Location);

        Assert.Equal("mapped.cs", compilerDiagnostic.Location.GetMappedLineSpan().Path);
        Assert.Equal("original.cs", location!.FilePath);
        Assert.Equal(source.IndexOf("Missing", StringComparison.Ordinal), location.Start);
    }

    [Fact]
    public void MetadataAndMissingLocations_DoNotInventSourceSpans()
    {
        var compilation = RoslynCompilationFactory.Create();
        var metadataLocation = Assert.Single(compilation.GetSpecialType(SpecialType.System_Object).Locations);

        Assert.Null(SourceLocationConverter.FromLocation(Location.None));
        Assert.Null(SourceLocationConverter.FromLocation(metadataLocation));
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void ImmediateDiagnostics_KeepExactTypeTokenAndUtf16PhysicalRange(string newline)
    {
        var source = string.Join(newline,
            "using Azure.Deployments.Extensibility.TypeGeneration.Attributes;",
            "// \U0001F9EA", "[ResourceType(\"R\")]", "public class R", "{", "    public double Bad { get; set; }", "}");
        var compilation = RoslynCompilationFactory.Create(source, "physical.cs");
        var result = new TypeGenerationFrontend().ExtractContribution(compilation);
        var local = Assert.Single(result.LocalDiagnostics);
        var location = Assert.IsType<SourceLocation>(local.Diagnostic.SourceLocation);
        var entry = result.SourceProvenance.Locations[location];

        Assert.Null(result.Contribution);
        Assert.Same(compilation.SyntaxTrees.Single(), local.PrimaryLocation!.SourceTree);
        Assert.Equal(source.IndexOf("double", StringComparison.Ordinal), location.Start);
        Assert.Equal(6, location.Length);
        Assert.Equal("double", source.Substring(location.Start, location.Length));
        Assert.NotEqual(location.Start, Encoding.UTF8.GetByteCount(source[..location.Start]));
        Assert.Equal(new("physical.cs", 6, 12, 6, 18), entry.Physical);
        Assert.Null(entry.Mapped);
        Assert.NotNull(entry.File.Checksum);
        Assert.Equal(Convert.ToHexString(compilation.SyntaxTrees.Single().GetText().GetChecksum().AsSpan()).ToLowerInvariant(), entry.File.Checksum.Value);
        Assert.Same(local.PrimaryLocation, local.ToRoslynDiagnostic(compilation).Location);
    }

    [Theory]
    [InlineData("#line 200 \"logical.cs\"", 203)]
    [InlineData("#line hidden", 0)]
    public async Task CapturedCoordinates_SeparateVisibleMappingFromPhysicalAndHiddenRanges(string directive, int mappedLine)
    {
        var source = Import + directive + "\n[ResourceType(\"R\")]\npublic class R\n{\n    public double Bad { get; set; }\n}";
        var compilation = RoslynCompilationFactory.Create(source, "physical.cs");
        var result = new TypeGenerationFrontend().Build(compilation, new("E", "1"));
        var diagnostic = Assert.Single(result.Diagnostics);
        var entry = result.SourceProvenance.Locations[diagnostic.SourceLocation!];
        var formatter = await ProjectDiagnosticFormatter.CreateAsync(compilation, provenance: result.SourceProvenance);

        Assert.Equal("physical.cs", diagnostic.SourceLocation!.FilePath);
        Assert.Equal(source.IndexOf("double", StringComparison.Ordinal), diagnostic.SourceLocation.Start);
        Assert.Equal(new("physical.cs", 6, 12, 6, 18), entry.Physical);
        if (mappedLine == 0)
        {
            Assert.Null(entry.Mapped);
            Assert.StartsWith("physical.cs(6,12):", formatter.Format(diagnostic));
        }
        else
        {
            Assert.Equal(new("logical.cs", mappedLine, 12, mappedLine, 18), entry.Mapped);
            Assert.StartsWith("logical.cs(203,12):", formatter.Format(diagnostic));
        }
    }

    [Fact]
    public async Task SamePathAndOffsets_KeepDistinctDocumentAndLocationIdentities()
    {
        var first = Import + "#line 100 \"first.cs\"\n[ResourceType(\"A\")] public class A { public double Bad { get; set; } }";
        var second = first.Replace("100", "200", StringComparison.Ordinal).Replace("first.cs", "other.cs", StringComparison.Ordinal)
            .Replace("\"A\"", "\"B\"", StringComparison.Ordinal).Replace("class A", "class B", StringComparison.Ordinal);
        var compilation = RoslynCompilationFactory.Create(("shared.cs", first), ("shared.cs", second));
        var result = new TypeGenerationFrontend().Build(compilation, new("E", "1"));
        var a = result.Diagnostics[0].SourceLocation!;
        var b = result.Diagnostics[1].SourceLocation!;

        Assert.Equal(a, b);
        Assert.NotSame(a, b);
        Assert.NotSame(result.SourceProvenance.Locations[a].File, result.SourceProvenance.Locations[b].File);
        Assert.False(result.SourceProvenance.Locations.ContainsKey(a with { }));
        var formatter = await ProjectDiagnosticFormatter.CreateAsync(compilation, provenance: result.SourceProvenance);
        Assert.StartsWith("first.cs(100,", formatter.Format(result.Diagnostics[0]));
        Assert.StartsWith("other.cs(200,", formatter.Format(result.Diagnostics[1]));
    }

    [Fact]
    public void IdenticalSourceTextInDifferentTrees_IsNotMergedByPathOrChecksum()
    {
        var first = CSharpSyntaxTree.ParseText("class A {}", path: "same.cs", encoding: Encoding.UTF8);
        var second = CSharpSyntaxTree.ParseText("class A {}", path: "same.cs", encoding: Encoding.UTF8);
        var compilation = RoslynCompilationFactory.Create().AddSyntaxTrees(first, second);
        var capture = new TypeGenerationSourceCapture(compilation, default);
        var a = capture.Capture(first.GetRoot().GetLocation())!;
        var b = capture.Capture(second.GetRoot().GetLocation())!;
        var provenance = capture.Snapshot();

        Assert.Equal(a, b);
        Assert.NotSame(a, b);
        Assert.NotSame(provenance.Locations[a].File, provenance.Locations[b].File);
        Assert.Equal(provenance.Locations[a].File.Checksum, provenance.Locations[b].File.Checksum);
    }

    [Theory]
    [InlineData(SourceHashAlgorithm.Sha1, "sha1", 40)]
    [InlineData(SourceHashAlgorithm.Sha256, "sha256", 64)]
    public void SourceTextChecksumAndZeroLengthEndSpan_AreCapturedWithoutFiles(SourceHashAlgorithm algorithm, string name, int digits)
    {
        var text = SourceText.From("// \U0001F9EA\n", Encoding.UTF8, algorithm);
        var tree = CSharpSyntaxTree.ParseText(text, path: "not-on-disk.cs");
        var compilation = RoslynCompilationFactory.Create().AddSyntaxTrees(tree);
        var capture = new TypeGenerationSourceCapture(compilation, default);
        var source = capture.Capture(Location.Create(tree, new TextSpan(text.Length, 0)))!;
        var entry = capture.Snapshot().Locations[source];

        Assert.Equal(text.Length, source.Start);
        Assert.Equal(0, source.Length);
        Assert.Equal(new("not-on-disk.cs", 2, 1, 2, 1), entry.Physical);
        Assert.Equal(name, entry.File.Checksum!.Algorithm);
        Assert.Equal(digits, entry.File.Checksum.Value.Length);
        Assert.False(File.Exists("not-on-disk.cs"));
    }

    [Fact]
    public void ExternalInheritedError_UsesTheLocalBaseTypeReference()
    {
        var reference = Library("namespace Shared; public class Base { public double Bad { get; set; } }");
        var source = Import + "[ResourceType(\"Child\")] public class Child : Shared.Base { }";
        var compilation = RoslynCompilationFactory.Create(source, "consumer.cs").AddReferences(reference);
        var result = new TypeGenerationFrontend().ExtractContribution(compilation);
        var diagnostic = Assert.Single(result.LocalDiagnostics);

        Assert.Equal("Shared.Base", source.Substring(diagnostic.PrimaryLocation!.SourceSpan.Start, diagnostic.PrimaryLocation.SourceSpan.Length));
        Assert.Contains("Child.bad", diagnostic.Diagnostic.Message);
        Assert.Contains("Shared.Base.Bad", diagnostic.Diagnostic.Message);
        Assert.Contains("Declaring assembly: SharedModels", diagnostic.Diagnostic.Message);
        Assert.Same(compilation.SyntaxTrees.Single(), diagnostic.PrimaryLocation.SourceTree);
    }

    [Fact]
    public void SharedExternalFailure_IsReportedAtEachResourceUseWithItsOwnPath()
    {
        var reference = Library("namespace Shared; public class Settings { public double Bad { get; set; } }");
        var source = Import + """
            [ResourceType("First")] public class First { public Shared.Settings One { get; set; } = new(); }
            [ResourceType("Second")] public class Second { public Shared.Settings Two { get; set; } = new(); }
            """;
        var compilation = RoslynCompilationFactory.Create(source, "consumer.cs").AddReferences(reference);
        var result = new TypeGenerationFrontend().ExtractContribution(compilation);

        Assert.Null(result.Contribution);
        Assert.Equal(2, result.LocalDiagnostics.Length);
        Assert.Contains("First.one.bad", result.LocalDiagnostics[0].Diagnostic.Message);
        Assert.Contains("Second.two.bad", result.LocalDiagnostics[1].Diagnostic.Message);
        Assert.NotEqual(result.LocalDiagnostics[0].PrimaryLocation!.SourceSpan.Start, result.LocalDiagnostics[1].PrimaryLocation!.SourceSpan.Start);
        Assert.All(result.LocalDiagnostics, local =>
        {
            Assert.Equal("Shared.Settings", source.Substring(local.PrimaryLocation!.SourceSpan.Start, local.PrimaryLocation.SourceSpan.Length));
            Assert.Contains("Shared.Settings.Bad", local.Diagnostic.Message);
            Assert.Contains("SharedModels", local.Diagnostic.Message);
        });
    }

    [Fact]
    public void CollectionAndDictionaryPaths_KeepTheOriginalLocalAnchor()
    {
        var reference = Library("namespace Shared; public class Rule { public double Condition { get; set; } }");
        var source = Import + """
            [ResourceType("R")] public class R
            {
                public System.Collections.Generic.List<Shared.Rule> Rules { get; set; } = new();
                public System.Collections.Generic.Dictionary<string, Shared.Rule> Labels { get; set; } = new();
            }
            """;
        var result = new TypeGenerationFrontend().ExtractContribution(RoslynCompilationFactory.Create(source).AddReferences(reference));

        Assert.Equal(2, result.LocalDiagnostics.Length);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Message.Contains("R.rules[].condition", StringComparison.Ordinal));
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Message.Contains("R.labels[*].condition", StringComparison.Ordinal));
        Assert.All(result.LocalDiagnostics, local => Assert.Contains("Shared.Rule", source.Substring(local.PrimaryLocation!.SourceSpan.Start, local.PrimaryLocation.SourceSpan.Length)));
    }

    [Fact]
    public void DeferredConfigurationErrors_RetainRelatedSpansWithoutRoslynObjects()
    {
        var source = Import + """
            [ResourceType("Good")] public class Good { }
            [BicepConfiguration] public class Settings
            {
                public int URL { get; set; }
                public int uRL { get; set; }
            }
            """;
        var result = new TypeGenerationFrontend().ExtractContribution(RoslynCompilationFactory.Create(source, "config.cs"));
        var contribution = result.Contribution!;
        var candidate = Assert.Single(contribution.ConfigurationCandidates);

        Assert.Empty(result.LocalDiagnostics);
        Assert.Null(candidate.Schema);
        Assert.Equal(2, candidate.Diagnostics.Length);
        foreach (var diagnostic in candidate.Diagnostics)
        {
            var other = Assert.Single(contribution.SourceProvenance.GetRelatedLocations(diagnostic));
            Assert.NotSame(diagnostic.SourceLocation, other);
            Assert.Equal("config.cs", contribution.SourceProvenance.Locations[other].File.Path);
            Assert.Equal(TypeGenDiagnosticCodes.DuplicatePropertyName, diagnostic.Code);
            Assert.Contains("Settings.uRL", diagnostic.Message);
        }
    }

    [Fact]
    public void RegistrationConflicts_HaveCurrentTreePrimaryAndAdditionalLocations()
    {
        var compilation = RoslynCompilationFactory.Create(
            ("a.cs", Import + "[ResourceType(\"Same\")] public class A {}"),
            ("b.cs", Import + "[ResourceType(\"Same\")] public class B {}"));
        var result = new TypeGenerationFrontend().ExtractContribution(compilation);

        Assert.Equal(2, result.LocalDiagnostics.Length);
        foreach (var local in result.LocalDiagnostics)
        {
            var additional = Assert.Single(local.AdditionalLocations);
            Assert.NotSame(local.PrimaryLocation!.SourceTree, additional.SourceTree);
            var reported = local.ToRoslynDiagnostic(compilation);
            Assert.Same(additional, Assert.Single(reported.AdditionalLocations));
        }
    }

    [Fact]
    public void MetadataDeclarations_StayLocationlessWhileLocalUsesKeepTheirOrigins()
    {
        var compilation = RoslynCompilationFactory.Create(Import + """
            [ResourceType("R")] public class R { public Shared.Child Child { get; set; } = new(); }
            """, "consumer.cs").AddReferences(Library("namespace Shared; public class Child { public string Value { get; set; } = \"\"; }"));
        var result = new TypeGenerationFrontend().ExtractContribution(compilation);
        var resource = Assert.Single(result.Contribution!.ResourceTypes);
        var use = Assert.Single(Assert.IsType<ObjectTypeDefinition>(resource.Body).Properties);
        var child = Assert.IsType<ObjectTypeDefinition>(use.Type);

        Assert.NotNull(use.SourceLocation);
        Assert.Null(child.SourceLocation);
        Assert.Null(Assert.Single(child.Properties).SourceLocation);
        Assert.All(result.Contribution.SourceProvenance.Locations.Values, entry => Assert.Equal("consumer.cs", entry.File.Path));
    }

    [Fact]
    public void AvailableReferencedSource_IsRealProvenanceButNotAnImmediateHostLocation()
    {
        var library = RoslynCompilationFactory.Create("namespace Shared; public class Base { public double Bad { get; set; } }", "library.cs")
            .WithAssemblyName("SharedSource");
        var source = Import + "[ResourceType(\"R\")] public class R : Shared.Base {}";
        var compilation = RoslynCompilationFactory.Create(source, "consumer.cs").AddReferences(library.ToMetadataReference());
        var result = new TypeGenerationFrontend().ExtractContribution(compilation);
        var local = Assert.Single(result.LocalDiagnostics);
        var origin = Assert.Single(result.SourceProvenance.GetRelatedLocations(local.Diagnostic));

        Assert.Same(compilation.SyntaxTrees.Single(), local.PrimaryLocation!.SourceTree);
        Assert.Contains("Shared.Base.Bad", local.Diagnostic.Message);
        Assert.Equal("library.cs", origin.FilePath);
        Assert.Equal("library.cs", result.SourceProvenance.Locations[origin].File.Path);
        Assert.Empty(local.AdditionalLocations);
        Assert.Empty(local.ToRoslynDiagnostic(compilation).AdditionalLocations);

        var validLibrary = RoslynCompilationFactory.Create("namespace Shared; public class Base { public int Value { get; set; } }", "generated.virtual.cs")
            .WithAssemblyName("SharedSource");
        var valid = new TypeGenerationFrontend().ExtractContribution(
            RoslynCompilationFactory.Create(source, "consumer.cs").AddReferences(validLibrary.ToMetadataReference()));
        var property = Assert.Single(Assert.IsType<ObjectTypeDefinition>(Assert.Single(valid.Contribution!.ResourceTypes).Body).Properties);
        Assert.Equal("generated.virtual.cs", property.SourceLocation!.FilePath);
        Assert.Equal("generated.virtual.cs", valid.Contribution.SourceProvenance.Locations[property.SourceLocation].File.Path);
    }

    [Fact]
    public async Task BackendDiagnostics_UseCapturedMappedPositionsAfterSourceDisappears()
    {
        var directory = Path.Combine(Path.GetTempPath(), "typegen-provenance-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "input.cs");
        try
        {
            var source = Import + "#line 50 \"virtual.cs\"\n[ResourceType(\"R\")] public class R { public int Value { get; set; } }";
            File.WriteAllText(path, source);
            var compilation = RoslynCompilationFactory.Create(source, path);
            var result = new TypeGenerationFrontend().Build(compilation, new("E", "1"));
            var resource = Assert.Single(result.Model!.ResourceTypes);
            var body = Assert.IsType<ObjectTypeDefinition>(resource.Body);
            var property = Assert.Single(body.Properties);
            var broken = result.Model with
            {
                ResourceTypes = [resource with { Body = body with { Properties = [property with { Flags = (PropertyFlags)32 }] } }],
            };
            var formatter = await ProjectDiagnosticFormatter.CreateAsync(compilation, provenance: result.SourceProvenance);
            File.Delete(path);
            var diagnostic = Assert.Single(TypeGenerationModelValidator.Validate(broken));

            Assert.Same(property.SourceLocation, diagnostic.SourceLocation);
            Assert.StartsWith("virtual.cs(50,", formatter.Format(diagnostic));
            Assert.False(File.Exists(path));
        }
        finally
        {
            File.Delete(path);
            Directory.Delete(directory);
        }
    }

    [Fact]
    public void RoslynAdapter_ReportsRealLocationsAndCannotTurnSuppressedErrorsIntoSuccess()
    {
        var compilation = RoslynCompilationFactory.Create(Import + "[ResourceType(\"R\")] public class R { public double Bad { get; set; } }");
        var generator = new DiagnosticProbeGenerator();
        GeneratorDriver driver = CSharpGeneratorDriver.Create([generator.AsSourceGenerator()],
            parseOptions: (CSharpParseOptions)compilation.SyntaxTrees.Single().Options);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out _, out var reported);
        var diagnostic = Assert.Single(reported);

        Assert.Equal(TypeGenDiagnosticCodes.UnsupportedType, diagnostic.Id);
        Assert.Same(compilation.SyntaxTrees.Single(), diagnostic.Location.SourceTree);
        Assert.Null(generator.LastResult!.Contribution);
        var suppressed = compilation.WithOptions(compilation.Options.WithSpecificDiagnosticOptions(
            compilation.Options.SpecificDiagnosticOptions.SetItem(TypeGenDiagnosticCodes.UnsupportedType, ReportDiagnostic.Suppress)));
        driver.RunGeneratorsAndUpdateCompilation(suppressed, out _, out _);
        Assert.Null(generator.LastResult!.Contribution);
    }

    [Fact]
    public void RoslynAdapter_RejectsAForeignSyntaxTree()
    {
        var local = RoslynCompilationFactory.Create("class Local {}");
        var foreign = RoslynCompilationFactory.Create("class Foreign {}");
        var diagnostic = new TypeGenerationLocalDiagnostic(
            new("TG1501", TypeGenDiagnosticSeverity.Error, "Failure.", null),
            foreign.SyntaxTrees.Single().GetRoot().GetLocation(), []);
        Assert.Throws<ArgumentException>(() => diagnostic.ToRoslynDiagnostic(local));
    }

    [Fact(Timeout = 10000)]
    public async Task DiagnosticReplay_DoesNotExpandEveryPathThroughAValidSharedDag()
    {
        var source = new StringBuilder(Import + "[ResourceType(\"R\")] public class R : N0 {}\n");
        for (var index = 0; index < 35; index++)
            source.AppendLine($"public class N{index} {{ public N{index + 1} First {{ get; set; }} = new(); public N{index + 1} Second {{ get; set; }} = new(); }}");
        source.AppendLine("public class N35 { public int Value { get; set; } }");
        var result = await Task.Run(() => new TypeGenerationFrontend().ExtractContribution(RoslynCompilationFactory.Create(source.ToString())));

        Assert.Empty(result.Diagnostics);
        var body = Assert.IsType<ObjectTypeDefinition>(Assert.Single(result.Contribution!.ResourceTypes).Body);
        Assert.Same(body.Properties[0].Type, body.Properties[1].Type);
    }

    private static PortableExecutableReference Library(string source) =>
        RoslynCompilationFactory.EmitReference(RoslynCompilationFactory.Create(source).WithAssemblyName("SharedModels"));

    private sealed class DiagnosticProbeGenerator : IIncrementalGenerator
    {
        public TypeGenerationContributionResult? LastResult { get; private set; }

        public void Initialize(IncrementalGeneratorInitializationContext context) =>
            context.RegisterSourceOutput(context.CompilationProvider, (production, compilation) =>
            {
                LastResult = new TypeGenerationFrontend().ExtractContribution(compilation, production.CancellationToken);
                foreach (var diagnostic in LastResult.LocalDiagnostics)
                    production.ReportDiagnostic(diagnostic.ToRoslynDiagnostic(compilation));
            });
    }
}
