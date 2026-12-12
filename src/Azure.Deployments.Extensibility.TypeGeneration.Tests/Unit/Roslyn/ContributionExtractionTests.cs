// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Azure.Deployments.Extensibility.TypeGeneration.Backend.Validation;
using Azure.Deployments.Extensibility.TypeGeneration.Diagnostics;
using Azure.Deployments.Extensibility.TypeGeneration.Roslyn;
using Azure.Deployments.Extensibility.TypeGeneration.Semantics;
using Azure.Deployments.Extensibility.TypeGeneration.Tests.Support;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Azure.Deployments.Extensibility.TypeGeneration.Tests.Unit.Roslyn;

[Trait("Category", "Unit")]
public class ContributionExtractionTests
{
    private const string Sdk = "Azure.Deployments.Extensibility.TypeGeneration.Sdk";
    private const string Import = "using Azure.Deployments.Extensibility.TypeGeneration.Attributes;\n";

    [Fact]
    public void ExistingAuthoringFixture_HasEquivalentStandaloneAndContributionSemantics()
    {
        var compilation = RoslynCompilationFactory.Create(ContosoAuthoringFixture.Sources.ToArray());
        var frontend = new TypeGenerationFrontend();
        var result = frontend.ExtractContribution(compilation);
        var contribution = Assert.IsType<TypeGenerationProjectContribution>(result.Contribution);
        var configuration = Assert.Single(contribution.ConfigurationCandidates);
        var standalone = frontend.Build(compilation, new("Contoso", "1.2"));

        Assert.True(standalone.Succeeded);
        Assert.Empty(result.Diagnostics);
        Assert.Empty(configuration.Diagnostics);
        Assert.True(SemanticModelComparer.AreEqual(standalone.Model, standalone.Model! with
        {
            ResourceTypes = contribution.ResourceTypes,
            Configuration = configuration.Schema,
        }));
    }

    [Theory]
    [InlineData("")]
    [InlineData("public class Plain { public int Value { get; set; } }")]
    [InlineData("""
        namespace Azure.Deployments.Extensibility.TypeGeneration.Attributes
        {
            public class ResourceTypeAttribute(string name) : System.Attribute { }
            [ResourceType("NotAnSdkRegistration")] public class Plain { }
        }
        """)]
    public void NoSdkReference_ProducesEmptyContributionWithoutExtensionMetadata(string source)
    {
        var result = new TypeGenerationFrontend().ExtractContribution(WithoutSdk(RoslynCompilationFactory.Create(source)));

        Assert.Empty(result.Diagnostics);
        Assert.Empty(result.Contribution!.ResourceTypes);
        Assert.Empty(result.Contribution.ConfigurationCandidates);
    }

    [Fact]
    public void RecognizedIncompatibleSdk_IsNotTreatedAsAnAbsentSdk()
    {
        var incomplete = WithoutSdk(RoslynCompilationFactory.Create("""
            namespace Azure.Deployments.Extensibility.TypeGeneration.Attributes;
            public class ResourceTypeAttribute : System.Attribute { }
            """)).WithAssemblyName(Sdk);
        var compilation = WithoutSdk(RoslynCompilationFactory.Create()).AddReferences(
            RoslynCompilationFactory.EmitReference(incomplete));
        var result = new TypeGenerationFrontend().ExtractContribution(compilation);

        Assert.Null(result.Contribution);
        Assert.Equal(TypeGenDiagnosticCodes.InvalidAuthoringSdk, Assert.Single(result.Diagnostics).Code);
        Assert.Contains(Sdk, result.Diagnostics[0].Message);
    }

    [Fact]
    public void ExpectedTypeNames_WithIncompatibleMembers_AreRejected()
    {
        var incompatible = WithoutSdk(RoslynCompilationFactory.Create("""
            namespace Azure.Deployments.Extensibility.TypeGeneration.Attributes;
            public class ResourceTypeAttribute : System.Attribute { }
            public class TypePropertyAttribute : System.Attribute { }
            public class BicepConfigurationAttribute : System.Attribute { }
            """)).WithAssemblyName(Sdk);
        var compilation = WithoutSdk(RoslynCompilationFactory.Create()).AddReferences(
            RoslynCompilationFactory.EmitReference(incompatible));
        var result = new TypeGenerationFrontend().ExtractContribution(compilation);

        Assert.Null(result.Contribution);
        Assert.Equal(TypeGenDiagnosticCodes.InvalidAuthoringSdk, Assert.Single(result.Diagnostics).Code);
        Assert.Contains("incompatible", result.Diagnostics[0].Message);
    }

    [Fact]
    public void AmbiguousFullName_IsAContractErrorRatherThanEmptySuccess()
    {
        var shadow = RoslynCompilationFactory.Create("""
            namespace Azure.Deployments.Extensibility.TypeGeneration.Attributes;
            public class ResourceTypeAttribute : System.Attribute { }
            """).WithAssemblyName("Shadow");
        var compilation = RoslynCompilationFactory.Create().AddReferences(RoslynCompilationFactory.EmitReference(shadow));
        var result = new TypeGenerationFrontend().ExtractContribution(compilation);

        Assert.Null(result.Contribution);
        Assert.Equal(TypeGenDiagnosticCodes.InvalidAuthoringSdk, Assert.Single(result.Diagnostics).Code);
    }

    [Fact]
    public void LocalPartialNestedAndExplicitInheritedSchemas_UseOnlyTheirOwnRegistrations()
    {
        var reference = RoslynCompilationFactory.EmitReference(RoslynCompilationFactory.Create(Import + """
            [ResourceType("External")] public class Base
            {
                public string Name { get; set; } = "";
            }
            """).WithAssemblyName("ExternalModels"));
        var compilation = RoslynCompilationFactory.Create(
            ("one.cs", Import + """
                public class Unmarked : Base { }
                public partial class Outer
                {
                    [ResourceType("Local")] public partial class Local : Base { }
                }
                """),
            ("two.cs", "public partial class Outer { public partial class Local { public Base? Parent { get; set; } } }"))
            .AddReferences(reference);
        var resource = Assert.Single(new TypeGenerationFrontend().ExtractContribution(compilation).Contribution!.ResourceTypes);

        Assert.Equal("Local", resource.Name);
        var body = Assert.IsType<ObjectTypeDefinition>(resource.Body);
        Assert.Equal(["parent", "name"], body.Properties.Select(p => p.Name));
        var parent = Assert.IsType<UnionTypeDefinition>(body.Properties[0].Type);
        Assert.IsType<ObjectTypeDefinition>(parent.Elements[0].Type);
        Assert.IsType<StringTypeDefinition>(body.Properties[1].Type);
    }

    [Fact]
    public void DisjointRegistrations_KeepDistinctBodiesAndOriginalVersionOrder()
    {
        var compilation = RoslynCompilationFactory.Create(Import + """
            [ResourceType("R", ApiVersions = new[] { "v2", "v1" })]
            public class First { public string Text { get; set; } = ""; }
            [ResourceType("R", ApiVersions = new[] { "V1", "v3" })]
            public class Second { public int Number { get; set; } }
            """);
        var frontend = new TypeGenerationFrontend();
        var contribution = frontend.ExtractContribution(compilation).Contribution!;
        var standalone = frontend.Build(compilation, new("E", "1"));

        Assert.True(standalone.Succeeded);
        Assert.Equal<string>(["v2", "v1"], contribution.ResourceTypes[0].ApiVersions);
        Assert.Equal<string>(["V1", "v3"], contribution.ResourceTypes[1].ApiVersions);
        Assert.Equal("text", Assert.Single(Assert.IsType<ObjectTypeDefinition>(contribution.ResourceTypes[0].Body).Properties).Name);
        Assert.Equal("number", Assert.Single(Assert.IsType<ObjectTypeDefinition>(contribution.ResourceTypes[1].Body).Properties).Name);
        Assert.NotSame(contribution.ResourceTypes[0].Body, contribution.ResourceTypes[1].Body);
        Assert.Empty(TypeGenerationModelValidator.Validate(standalone.Model!));
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("", ", ApiVersions = new[] { \"v1\" }")]
    [InlineData(", ApiVersions = new[] { \"v2\", \"v1\" }", ", ApiVersions = new[] { \"v1\", \"v3\" }")]
    public void Conflicts_RejectTheEntireContribution(string first, string second)
    {
        var result = Extract($"[ResourceType(\"R\"{first})] public class A {{ }}\n" +
            $"[ResourceType(\"R\"{second})] public class B {{ }}\n[ResourceType(\"Good\")] public class Good {{ }}");

        Assert.Null(result.Contribution);
        Assert.Equal(2, result.Diagnostics.Length);
        Assert.All(result.Diagnostics, d => Assert.Equal(TypeGenDiagnosticCodes.DuplicateResourceName, d.Code));
    }

    [Fact]
    public void FailedConfiguration_DoesNotPolluteResourcesOrOtherCandidates()
    {
        var result = Extract("""
            public class Node { public Node? Next { get; set; } }
            [ResourceType("R")] public class Resource { public Node Node { get; set; } = new(); }
            [BicepConfiguration] public class AInvalid
            {
                public Node Node { get; set; } = new();
                public double Bad { get; set; }
            }
            [BicepConfiguration] public class BValid { public Node Node { get; set; } = new(); }
            """);

        Assert.Empty(result.Diagnostics);
        var contribution = Assert.IsType<TypeGenerationProjectContribution>(result.Contribution);
        var invalid = contribution.ConfigurationCandidates[0];
        var valid = contribution.ConfigurationCandidates[1];
        Assert.Null(invalid.Schema);
        Assert.Equal(TypeGenDiagnosticCodes.UnsupportedType, Assert.Single(invalid.Diagnostics).Code);
        Assert.NotNull(invalid.SourceLocation);
        Assert.Empty(valid.Diagnostics);
        var node = Assert.IsType<ObjectTypeDefinition>(Assert.Single(
            Assert.IsType<ObjectTypeDefinition>(Assert.Single(contribution.ResourceTypes).Body).Properties).Type);
        Assert.Same(node, Assert.Single(Assert.IsType<ObjectTypeDefinition>(valid.Schema).Properties).Type);
        Assert.Same(node, Assert.IsType<UnionTypeDefinition>(Assert.Single(node.Properties).Type).Elements[0].Type);
    }

    [Theory]
    [InlineData("[BicepConfiguration] public class Settings { public double Bad { get; set; } }", TypeGenDiagnosticCodes.UnsupportedType)]
    [InlineData("[BicepConfiguration] public static class Settings { }", TypeGenDiagnosticCodes.UnsupportedSchema)]
    [InlineData("[BicepConfiguration, BicepConfiguration] public class Settings { }", TypeGenDiagnosticCodes.InvalidAuthoringAttribute)]
    public void ConfigurationOnlyFailures_AreDeferred(string source, string code)
    {
        var result = Extract(source);
        Assert.Empty(result.Diagnostics);
        Assert.Empty(result.Contribution!.ResourceTypes);
        var candidate = Assert.Single(result.Contribution.ConfigurationCandidates);
        Assert.Null(candidate.Schema);
        Assert.NotEmpty(candidate.Diagnostics);
        Assert.All(candidate.Diagnostics, diagnostic => Assert.Equal(code, diagnostic.Code));
    }

    [Fact]
    public void StandaloneBuild_SelectsItsOwnCandidatesAndRetainsCompilerPolicy()
    {
        var compilation = RoslynCompilationFactory.Create(Import + """
            [BicepConfiguration] public class A { public double Bad { get; set; } }
            [BicepConfiguration] public class B { public string Value { get; set; } = ""; }
            """);
        var frontend = new TypeGenerationFrontend();
        var contribution = frontend.ExtractContribution(compilation);
        Assert.Empty(contribution.Diagnostics);
        Assert.Equal(2, contribution.Contribution!.ConfigurationCandidates.Length);
        var standalone = frontend.Build(compilation, new("E", "1"));
        Assert.Null(standalone.Model);
        Assert.Contains(standalone.Diagnostics, d => d.Code == TypeGenDiagnosticCodes.UnsupportedType);
        Assert.Equal(2, standalone.Diagnostics.Count(d => d.Code == TypeGenDiagnosticCodes.MultipleConfigurations));
    }

    [Fact]
    public void BadResource_RemainsImmediateEvenWhenAlsoUsedByConfiguration()
    {
        var result = Extract("""
            public class Bad { public double Value { get; set; } }
            [ResourceType("Good")] public class Good { }
            [ResourceType("Bad")] public class Resource { public Bad Value { get; set; } = new(); }
            [BicepConfiguration] public class Settings { public Bad Value { get; set; } = new(); }
            """);
        Assert.Null(result.Contribution);
        Assert.Equal(TypeGenDiagnosticCodes.UnsupportedType, Assert.Single(result.Diagnostics).Code);
    }

    [Fact]
    public void UnrelatedCompilerErrors_AreNotReplayedByExtraction()
    {
        var compilation = RoslynCompilationFactory.Create(Import + """
            [ResourceType("R")] public class Resource { public int Value { get; set; } }
            public class RuntimeOnly { public int Get() => PeerGenerated.Value; }
            """);
        var frontend = new TypeGenerationFrontend();
        var extraction = frontend.ExtractContribution(compilation);
        Assert.Empty(extraction.Diagnostics);
        Assert.Single(extraction.Contribution!.ResourceTypes);
        var standalone = frontend.Build(compilation, new("E", "1"));
        Assert.Null(standalone.Model);
        Assert.All(standalone.Diagnostics, d => Assert.Equal(TypeGenDiagnosticCodes.CSharpCompilation, d.Code));
    }

    [Theory]
    [InlineData("[ResourceType(\"R\")] public class R { public MissingType Value { get; set; } }", TypeGenDiagnosticCodes.UnsupportedType)]
    [InlineData("[ResourceType(\"R\")] public class R : MissingBase { }", TypeGenDiagnosticCodes.UnsupportedType)]
    [InlineData("[ResourceType(Missing.Value)] public class R { }", TypeGenDiagnosticCodes.InvalidAuthoringAttribute)]
    [InlineData("[ResourceType(\"R\", ApiVersions = Missing.Value)] public class R { }", TypeGenDiagnosticCodes.InvalidApiVersions)]
    [InlineData("[ResourceType(\"R\", Name = \"Other\")] public class R { }", TypeGenDiagnosticCodes.InvalidAuthoringAttribute)]
    [InlineData("[ResourceType(\"R\")] public class R { [TypeProperty(Missing.Value)] public int Value { get; set; } }", TypeGenDiagnosticCodes.InvalidAuthoringAttribute)]
    [InlineData("[ResourceType(\"R\")] public class R { [TypeProperty(\"old\", Description = \"new\")] public int Value { get; set; } }", TypeGenDiagnosticCodes.InvalidAuthoringAttribute)]
    [InlineData("[ResourceType(\"R\")] public class R { public int Value { get; set; } public int Value { get; set; } }", TypeGenDiagnosticCodes.DuplicatePropertyName)]
    [InlineData("[ResourceType(\"R\")] public class R { [TypeProperty(\"a\"), TypeProperty(\"b\")] public int Value { get; set; } }", TypeGenDiagnosticCodes.InvalidAuthoringAttribute)]
    public void SchemaBindingErrors_FailWithoutCompilerDiagnosticReplay(string source, string code)
    {
        var result = Extract(source);
        Assert.Null(result.Contribution);
        Assert.Contains(result.Diagnostics, d => d.Code == code);
        Assert.DoesNotContain(result.Diagnostics, d => d.Code == TypeGenDiagnosticCodes.CSharpCompilation);
    }

    [Fact]
    public async Task RepeatedConcurrentAndCancelledCalls_DoNotLeakCandidateOrMappingState()
    {
        var frontend = new TypeGenerationFrontend();
        var good = RoslynCompilationFactory.Create(Import + "[ResourceType(\"Good\")] public class R { public string Text { get; set; } = \"\"; }");
        var bad = RoslynCompilationFactory.Create(Import + "[ResourceType(\"Bad\")] public class R { public double Value { get; set; } }");
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(() => frontend.ExtractContribution(i % 2 == 0 ? good : bad))));
        for (var index = 0; index < results.Length; index++)
        {
            if (index % 2 == 0)
            {
                Assert.Equal("Good", Assert.Single(results[index].Contribution!.ResourceTypes).Name);
                Assert.Empty(results[index].Diagnostics);
            }
            else
            {
                Assert.Null(results[index].Contribution);
                Assert.Equal(TypeGenDiagnosticCodes.UnsupportedType, Assert.Single(results[index].Diagnostics).Code);
            }
        }
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => frontend.ExtractContribution(good, cancellation.Token));
        Assert.Throws<ArgumentNullException>(() => frontend.ExtractContribution(null!));
        Assert.NotNull(frontend.ExtractContribution(good).Contribution);
    }

    private static TypeGenerationContributionResult Extract(string source) =>
        new TypeGenerationFrontend().ExtractContribution(RoslynCompilationFactory.Create(Import + source));

    private static CSharpCompilation WithoutSdk(CSharpCompilation compilation) => compilation.RemoveReferences(
        compilation.References.Where(reference => Path.GetFileName(reference.Display) == Sdk + ".dll"));
}
