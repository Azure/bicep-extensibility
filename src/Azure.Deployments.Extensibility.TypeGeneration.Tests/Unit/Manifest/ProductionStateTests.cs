// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Text;
using Azure.Deployments.Extensibility.TypeGeneration.Diagnostics;
using Azure.Deployments.Extensibility.TypeGeneration.Manifest;
using Azure.Deployments.Extensibility.TypeGeneration.Tests.Support;
using Bicep.TypeGeneration.Generator;
using Bicep.TypeGeneration.MSBuild.Artifacts;
using Bicep.TypeGeneration.MSBuild.Production;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Azure.Deployments.Extensibility.TypeGeneration.Tests.Unit.Manifest;

[Trait("Category", "Unit")]
public class ProductionStateTests
{
    [Theory]
    [InlineData("valid")]
    [InlineData("carrier-hash")]
    [InlineData("dll-hash")]
    [InlineData("header-context")]
    [InlineData("assembly-identity")]
    [InlineData("producer-version")]
    public void LocalVerifier_BindsOriginalBytesIdentityAndCurrentContext(string scenario)
    {
        using var fixture = new Artifacts();
        var context = fixture.Context;
        var compilation = RoslynCompilationFactory.Create("public class Empty { }");
        var producer = context.WithAssembly(compilation.Assembly.Identity.Name, compilation.Assembly.Identity.ToString());
        if (scenario == "header-context") { producer = producer with { Project = producer.Project with { Configuration = "Debug" } }; }
        if (scenario == "assembly-identity") { producer = producer with { Project = producer.Project with { AssemblyName = "Other", AssemblyIdentity = "Other, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null" } }; }
        if (scenario == "producer-version") { producer = producer with { ProducerVersion = "0.0.0" }; }
        var payload = new TypeGenerationManifestCodec().Encode(new([], [], TypeGenerationSourceProvenance.Empty), producer);
        var carrier = TypeGenerationManifestCarrier.Write(payload);
        var dllCarrier = scenario == "dll-hash" ? carrier.Replace(payload.ContentHash, "sha256:" + new string('b', 64), StringComparison.Ordinal) : carrier;
        var emitted = compilation.AddSyntaxTrees(CSharpSyntaxTree.ParseText(dllCarrier, new CSharpParseOptions(LanguageVersion.CSharp12)));
        using (var stream = File.Create(fixture.Plan.ImplementationAssemblyPath))
        {
            var result = emitted.Emit(stream);
            Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
        }
        File.WriteAllText(fixture.Plan.CarrierPath, scenario == "carrier-hash" ? carrier.Replace(payload.ContentHash, "sha256:" + new string('a', 64), StringComparison.Ordinal) : carrier);
        var files = new[] { fixture.Plan.CarrierPath, fixture.Plan.ImplementationAssemblyPath };
        var before = files.Select(path => (Bytes: File.ReadAllBytes(path), Time: File.GetLastWriteTimeUtc(path))).ToArray();
        if (scenario == "valid")
        {
            var verified = ContributionArtifactVerifier.Verify(context, files[0], files[1]);
            Assert.Equal(payload.ContentHash, verified.ManifestContentHash);
            Assert.NotEqual(Guid.Empty, verified.AssemblyMvid);
            Assert.Equal(producer.Project, verified.Header.Project);
        }
        else
        {
            var error = Record.Exception(() => ContributionArtifactVerifier.Verify(context, files[0], files[1]));
            Assert.True(error is ContributionArtifactException or TypeGenerationManifestException, error?.ToString());
        }
        for (var index = 0; index < files.Length; index++)
        {
            Assert.Equal(before[index].Bytes, File.ReadAllBytes(files[index]));
            Assert.Equal(before[index].Time, File.GetLastWriteTimeUtc(files[index]));
        }
        Assert.False(File.Exists(fixture.Plan.ProducerContextPath));
        Assert.False(File.Exists(fixture.Plan.PendingMarkerPath));
    }

    [Fact]
    public void Preparation_UsesWriteIfDifferentAndRecoversMissingStampOrPending()
    {
        using var fixture = new Artifacts();
        var plan = fixture.Plan;
        var stamp = plan.StampBytes();
        File.WriteAllText(plan.CarrierPath, "old");
        Assert.NotNull(CompilationState.Prepare(plan, stamp, default));
        Assert.False(File.Exists(plan.CarrierPath));
        Assert.Equal(stamp, File.ReadAllBytes(plan.ProducerContextPath));
        File.WriteAllText(plan.CarrierPath, "valid previous carrier");
        File.Delete(plan.PendingMarkerPath);
        var time = DateTime.UtcNow.AddHours(-1);
        File.SetLastWriteTimeUtc(plan.CarrierPath, time);
        File.SetLastWriteTimeUtc(plan.ProducerContextPath, time);
        Assert.Null(CompilationState.Prepare(plan, stamp, default));
        Assert.Equal("valid previous carrier", File.ReadAllText(plan.CarrierPath));
        Assert.Equal(time, File.GetLastWriteTimeUtc(plan.CarrierPath));
        Assert.Equal(time, File.GetLastWriteTimeUtc(plan.ProducerContextPath));
        File.WriteAllText(plan.PendingMarkerPath, "malformed previous marker");
        Assert.Equal("previous pending compilation", CompilationState.Prepare(plan, stamp, default));
        Assert.False(File.Exists(plan.CarrierPath));
        Assert.Equal(CompilationState.PendingBytes, File.ReadAllBytes(plan.PendingMarkerPath));
        File.Delete(plan.PendingMarkerPath);
        File.Delete(plan.ProducerContextPath);
        File.WriteAllText(plan.CarrierPath, "cannot reuse without stamp");
        Assert.NotNull(CompilationState.Prepare(plan, stamp, default));
        Assert.False(File.Exists(plan.CarrierPath));
    }

    [Theory]
    [InlineData("Pending")]
    [InlineData("Invalidated")]
    [InlineData("Stamped")]
    public void Preparation_FailureAndCancellationKeepTheAttemptIncomplete(string stage)
    {
        using var fixture = new Artifacts();
        File.WriteAllText(fixture.Plan.CarrierPath, "old");
        var stamp = fixture.Plan.StampBytes();
        Assert.Throws<IOException>(() => CompilationState.Prepare(fixture.Plan, stamp, default,
            current => { if (current == stage) { throw new IOException("Injected preparation interruption."); } }));
        Assert.True(File.Exists(fixture.Plan.PendingMarkerPath));
        Assert.Equal(stage == "Pending", File.Exists(fixture.Plan.CarrierPath));
        Assert.Equal(stage == "Stamped", File.Exists(fixture.Plan.ProducerContextPath));
        Assert.Equal("previous pending compilation", CompilationState.Prepare(fixture.Plan, stamp, default));
        Assert.False(File.Exists(fixture.Plan.CarrierPath));

        using var cancelled = new CancellationTokenSource();
        Assert.Throws<OperationCanceledException>(() => CompilationState.Prepare(fixture.Plan, stamp, cancelled.Token,
            current => { if (current == stage) { cancelled.Cancel(); } }));
        Assert.True(File.Exists(fixture.Plan.PendingMarkerPath));
    }

    private sealed class Artifacts : IDisposable
    {
        private readonly string directory = Path.Combine(Path.GetTempPath(), "TypeGenerationArtifactTests", Guid.NewGuid().ToString("N"));
        public TypeGenerationBuildContext Context { get; }
        public OutputPlan Plan { get; }

        public Artifacts()
        {
            Directory.CreateDirectory(directory);
            Context = new(ContributionGenerator.ProducerVersion, Path.Combine(directory, "Fixture.csproj"), "net10.0",
                "Release", "AnyCPU", null, TypeGenerationManifestCodec.BuildVariantKey([]));
            var intermediate = Path.Combine(directory, "obj");
            var generated = Path.Combine(intermediate, "generated");
            var state = Path.Combine(intermediate, "bicep-type-generation");
            Plan = new(Context, intermediate, generated, Path.Combine(intermediate, "AttributeFixture.dll"),
                Path.Combine(generated, "Bicep.TypeGeneration.Generator", "Bicep.TypeGeneration.Generator.ContributionGenerator", TypeGenerationManifestCarrier.HintName),
                Path.Combine(state, "producer-context.json"), Path.Combine(state, "compilation.pending"), false, false, "", false, "");
            Directory.CreateDirectory(Path.GetDirectoryName(Plan.CarrierPath)!);
        }

        public void Dispose() => Directory.Delete(directory, recursive: true);
    }
}
