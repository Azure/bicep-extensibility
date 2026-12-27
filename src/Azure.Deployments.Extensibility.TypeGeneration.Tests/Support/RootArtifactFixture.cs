// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Immutable;
using System.Text;
using Azure.Deployments.Extensibility.TypeGeneration.Diagnostics;
using Azure.Deployments.Extensibility.TypeGeneration.Manifest;
using Azure.Deployments.Extensibility.TypeGeneration.Semantics;
using Bicep.TypeGeneration.MSBuild.Artifacts;
using Bicep.TypeGeneration.MSBuild.Publication;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Azure.Deployments.Extensibility.TypeGeneration.Tests.Support;

internal sealed class RootArtifactFixture : IDisposable
{
    public const string ProducerVersion = "1.0.0";
    public string DirectoryPath { get; } = Path.Combine(Path.GetTempPath(), "TypeGenerationRootTests", Guid.NewGuid().ToString("N"));
    public RootArtifactFixture() => Directory.CreateDirectory(DirectoryPath);

    public ManifestArtifactDescriptor Emit(string name, TypeGenerationProjectContribution contribution,
        string framework = "net10.0", string method = "1", string? variant = null, Func<byte[], byte[]>? transform = null,
        CSharpCompilation? sourceCompilation = null)
    {
        var project = Path.Combine(DirectoryPath, name, name + ".csproj");
        var intermediate = Path.Combine(DirectoryPath, name, "obj", framework);
        var carrier = Path.Combine(intermediate, "generated", "Contribution.g.cs");
        var implementation = Path.Combine(intermediate, name + ".dll");
        var stamp = Path.Combine(intermediate, "bicep-type-generation", "producer-context.json");
        Directory.CreateDirectory(Path.GetDirectoryName(carrier)!);
        Directory.CreateDirectory(Path.GetDirectoryName(stamp)!);
        File.WriteAllText(project, "<Project />");
        var compilation = sourceCompilation ?? RoslynCompilationFactory.Create("public static class Value { public static int Read() => " + method + "; }");
        compilation = compilation.WithAssemblyName(name).WithOptions(compilation.Options.WithDeterministic(true));
        var context = new TypeGenerationBuildContext(ProducerVersion, project, framework, "Release", "AnyCPU", null,
            variant ?? TypeGenerationManifestCodec.BuildVariantKey([KeyValuePair.Create("TargetFramework", framework)]));
        var payload = new TypeGenerationManifestCodec().Encode(contribution, context.WithAssembly(name, compilation.Assembly.Identity.ToString()));
        if (transform is not null)
        {
            var bytes = transform(payload.Utf8Json.ToArray());
            payload = new(bytes.ToImmutableArray(), TypeGenerationManifestCodec.ContentHash(bytes));
        }
        var source = TypeGenerationManifestCarrier.Write(payload);
        File.WriteAllText(carrier, source, new UTF8Encoding(false));
        compilation = compilation.AddSyntaxTrees(CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp12), encoding: Encoding.UTF8));
        using (var stream = File.Create(implementation))
        {
            var emitted = compilation.Emit(stream);
            Assert.True(emitted.Success, string.Join(Environment.NewLine, emitted.Diagnostics));
        }
        File.WriteAllBytes(stamp, context.Encode());
        using var assembly = File.OpenRead(implementation);
        var marker = AssemblyManifestMarkerReader.Read(assembly);
        return new(ProjectBuildInstanceKey.From(context), 1, ProducerVersion, name, marker.AssemblyIdentity,
            carrier, implementation, stamp, Path.Combine(Path.GetDirectoryName(stamp)!, "compilation.pending"), payload.ContentHash, marker.AssemblyMvid);
    }

    public static PackageOutputSlot Slot(ManifestArtifactDescriptor root) =>
        new(root.BuildInstance.ProjectPath, root.BuildInstance.TargetFramework, Path.GetDirectoryName(Path.GetDirectoryName(root.ProducerContextPath))!);
    public static PackageOutputRequest Output(ManifestArtifactDescriptor root, string? destination = null)
    {
        var slot = Slot(root);
        return new(slot, destination ?? slot.DefaultPackagePath, [], [slot.TargetFramework]);
    }

    public static TypeGenerationProjectContribution Contribution(params ResourceTypeDefinition[] resources) =>
        new(resources.ToImmutableArray(), [], TypeGenerationSourceProvenance.Empty);
    public static ResourceTypeDefinition Resource(string name, string[]? versions = null, ObjectTypeDefinition? body = null, SourceLocation? location = null) =>
        new() { Name = name, ApiVersions = (versions ?? []).ToImmutableArray(), Body = body ?? Object(name + "Body"), ResourceFunctions = [],
            ReadableScopes = ResourceScope.All, WritableScopes = ResourceScope.All, SourceLocation = location };
    public static ObjectTypeDefinition Object(string name, params PropertyDefinition[] properties) => new() { Name = name, Properties = properties.ToImmutableArray() };
    public static PropertyDefinition Property(string name, TypeDefinition? type = null) => new() { Name = name, Type = type ?? new StringTypeDefinition() };
    public void Dispose() => Directory.Delete(DirectoryPath, recursive: true);
}
