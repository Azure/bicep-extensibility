// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Azure.Deployments.Extensibility.TypeGeneration.Manifest;
using Bicep.TypeGeneration.MSBuild.Artifacts;
using Bicep.TypeGeneration.MSBuild.Production;
using Microsoft.Build.Framework;

namespace Bicep.TypeGeneration.MSBuild.Tasks;

public sealed class BicepTypeGenerationPrepareCompilation : ProductionTask
{
    [Required] public ITaskItem? Plan { get; set; }
    [Required] public string ExpectedStampBase64 { get; set; } = "";
    [Required] public string ContextToken { get; set; } = "";
    [Required] public string IntermediateOutputPath { get; set; } = "";
    [Required] public string GeneratedFilesOutputPath { get; set; } = "";
    [Required] public string EmitCompilerGeneratedFiles { get; set; } = "";
    [Required] public ITaskItem[] IntermediateAssembly { get; set; } = [];
    public ITaskItem[] CompileItems { get; set; } = [];
    public ITaskItem[] AnalyzerItems { get; set; } = [];
    [Required] public string ExpectedGeneratorPath { get; set; } = "";
    public ITaskItem[] AnalyzerConfigFiles { get; set; } = [];
    [Required] public string GeneratedAnalyzerConfigPath { get; set; } = "";
    public ITaskItem[] ReservedPaths { get; set; } = [];
    public ITaskItem[] NoneItems { get; set; } = [];
    public string DefaultItemsProjectPath { get; set; } = "";
    public string DesignTimeBuild { get; set; } = "";
    public string BuildingProject { get; set; } = "";
    public string SkipCompilerExecution { get; set; } = "";
    public string ProduceOnlyReferenceAssembly { get; set; } = "";
    public string DebugType { get; set; } = "";
    public string DisableFastUpToDateCheck { get; set; } = "";
    public string FormalBuild { get; set; } = "";
    internal Action<string>? Checkpoint { get; set; }

    protected override void Run()
    {
        var plan = OutputPlan.FromItem(Plan);
        ValidateCurrent(plan);
        var directory = Path.GetDirectoryName(plan.Context.ProjectPath)!;
        ProductionPaths.Check(ProductionPaths.Boolean(BuildingProject, nameof(BuildingProject)) &&
            !ProductionPaths.Boolean(DesignTimeBuild, nameof(DesignTimeBuild)) &&
            !ProductionPaths.Boolean(SkipCompilerExecution, nameof(SkipCompilerExecution)) &&
            !ProductionPaths.Boolean(ProduceOnlyReferenceAssembly, nameof(ProduceOnlyReferenceAssembly)) &&
            ProductionPaths.Boolean(FormalBuild, nameof(FormalBuild)), "A normal emitting formal C# compilation is required.");
        ProductionPaths.Check(!DebugType.Equals("embedded", StringComparison.OrdinalIgnoreCase), "DebugType=embedded is unsupported. Use a separate portable PDB or disable debug information.");
        ProductionPaths.Check(ProductionPaths.Boolean(DisableFastUpToDateCheck, nameof(DisableFastUpToDateCheck)), "DisableFastUpToDateCheck must remain true.");
        ProductionPaths.Check(ProductionPaths.Boolean(EmitCompilerGeneratedFiles, nameof(EmitCompilerGeneratedFiles)), "EmitCompilerGeneratedFiles must be true. Remove a conflicting global property.");
        ProductionPaths.Check(ProductionPaths.Comparer.Equals(ProductionPaths.File(ProjectPath, directory), plan.Context.ProjectPath) &&
            ProductionPaths.Comparer.Equals(ProductionPaths.Directory(IntermediateOutputPath, directory), plan.IntermediateDirectory) &&
            ProductionPaths.Comparer.Equals(ProductionPaths.Directory(GeneratedFilesOutputPath, directory), plan.GeneratedSourceDirectory),
            "The evaluated producer layout changed after planning.");
        RequireAssembly(plan, IntermediateAssembly);
        var expectedGenerator = ProductionPaths.File(ExpectedGeneratorPath, directory);
        var generators = AnalyzerItems.Select(item => ProductionPaths.File(item.ItemSpec, directory))
            .Where(path => Path.GetFileName(path).Equals(ReleaseInformation.GeneratorAssembly + ".dll", StringComparison.OrdinalIgnoreCase)).ToArray();
        ProductionPaths.Check(generators.Length == 1 && ProductionPaths.Comparer.Equals(generators[0], expectedGenerator) && File.Exists(expectedGenerator),
            "The exact installed Type Generation analyzer entry must be present once. Restore analyzer assets and rebuild.");
        var context = TypeGenerationBuildContext.Decode(ContextToken, ReleaseInformation.Version, Cancellation);
        ProductionPaths.Check(context == plan.Context, "The compiler context does not match the current output plan.");
        var stamp = TypeGenerationTransportEncoding.DecodeBase64(ExpectedStampBase64, "/stamp");
        ProductionPaths.Check(stamp.AsSpan().SequenceEqual(plan.StampBytes()), "The expected producer stamp is not the current canonical stamp.");
        ValidateAnalyzerConfig(plan);
        plan.ValidateInputs(CompileItems, rejectGeneratedSources: true);
        plan.ValidateInputs(plan.GetProtectedInputs(ReservedPaths, NoneItems, DefaultItemsProjectPath), rejectGeneratedSources: false);
        var recovery = CompilationState.Prepare(plan, stamp, Cancellation, Checkpoint);
        if (recovery is not null) { Log.LogMessage(MessageImportance.Normal, "Type Generation invalidated its carrier for {0}: {1}.", plan.Context.TargetFramework, recovery); }
    }

    internal static void RequireAssembly(OutputPlan plan, ITaskItem[] assemblies)
    {
        ProductionPaths.Check(assemblies.Length == 1 &&
            ProductionPaths.Comparer.Equals(ProductionPaths.File(assemblies[0].ItemSpec, Path.GetDirectoryName(plan.Context.ProjectPath)!),
                plan.ImplementationAssemblyPath), "The actual IntermediateAssembly differs from the selected implementation output.");
    }

    private void ValidateAnalyzerConfig(OutputPlan plan)
    {
        var directory = Path.GetDirectoryName(plan.Context.ProjectPath)!;
        var expected = ProductionPaths.File(GeneratedAnalyzerConfigPath, directory);
        var paths = AnalyzerConfigFiles.Select(item => ProductionPaths.File(item.ItemSpec, directory)).ToArray();
        ProductionPaths.Check(paths.Count(path => ProductionPaths.Comparer.Equals(path, expected)) == 1,
            "The SDK-generated analyzer config must participate in the actual compiler input once.");
        const string formalKey = "build_property.BicepTypeGenerationFormalBuild";
        const string contextKey = "build_property.BicepTypeGenerationProducerContext";
        foreach (var path in paths.Distinct(ProductionPaths.Comparer))
        {
            Cancellation.ThrowIfCancellationRequested();
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in File.ReadLines(path))
            {
                var line = raw.Trim();
                if (line.StartsWith('[')) { break; }
                if (line.Length == 0 || line[0] is '#' or ';') { continue; }
                var equal = line.IndexOf('=');
                if (equal < 0) { continue; }
                var key = line[..equal].Trim();
                if (key.Equals(formalKey, StringComparison.OrdinalIgnoreCase) || key.Equals(contextKey, StringComparison.OrdinalIgnoreCase) || key.Equals("is_global", StringComparison.OrdinalIgnoreCase))
                {
                    ProductionPaths.Check(values.TryAdd(key, line[(equal + 1)..].Trim()), $"Duplicate reserved analyzer-config setting in '{path}'.");
                }
            }
            var generated = ProductionPaths.Comparer.Equals(path, expected);
            var global = path.EndsWith(".globalconfig", StringComparison.OrdinalIgnoreCase) ||
                values.TryGetValue("is_global", out var flag) && flag.Equals("true", StringComparison.OrdinalIgnoreCase);
            if (generated)
            {
                ProductionPaths.Check(global && values.TryGetValue(formalKey, out var formal) && formal == "true" &&
                    values.TryGetValue(contextKey, out var context) && context == ContextToken,
                    "The SDK analyzer config does not contain the exact formal producer context. Check compiler-visible properties and config generation.");
            }
            else if (global)
            {
                ProductionPaths.Check((!values.TryGetValue(formalKey, out var formal) || formal == "true") &&
                    (!values.TryGetValue(contextKey, out var context) || context == ContextToken),
                    $"Global analyzer config '{path}' overrides a reserved Type Generation setting.");
            }
        }
    }
}

public sealed class BicepTypeGenerationVerifyContribution : ProductionTask
{
    [Required] public ITaskItem? Plan { get; set; }
    [Required] public string ExpectedStampBase64 { get; set; } = "";
    public bool Prepared { get; set; }
    [Required] public ITaskItem[] IntermediateAssembly { get; set; } = [];
    [Output] public ITaskItem? VerifiedArtifact { get; private set; }
    internal Action<string>? Checkpoint { get; set; }
    protected override void ClearOutputs() => VerifiedArtifact = null;

    protected override void Run()
    {
        ProductionPaths.Check(Prepared, "Local verification requires this execution's successful normal compiler preparation.");
        var plan = OutputPlan.FromItem(Plan);
        ValidateCurrent(plan);
        BicepTypeGenerationPrepareCompilation.RequireAssembly(plan, IntermediateAssembly);
        var stamp = TypeGenerationTransportEncoding.DecodeBase64(ExpectedStampBase64, "/stamp");
        ProductionPaths.Check(stamp.AsSpan().SequenceEqual(plan.StampBytes()), "The verification stamp does not match the current output plan.");
        CompilationState.RequireOpen(plan, stamp);
        var verified = ContributionArtifactVerifier.Verify(plan.Context, plan.CarrierPath, plan.ImplementationAssemblyPath, Cancellation);
        Checkpoint?.Invoke("Verified");
        Cancellation.ThrowIfCancellationRequested();
        var item = CompilationState.Descriptor(plan, verified);
        Checkpoint?.Invoke("Descriptor");
        Cancellation.ThrowIfCancellationRequested();
        File.Delete(plan.PendingMarkerPath);
        VerifiedArtifact = item;
        Log.LogMessage(MessageImportance.Normal, "Type Generation verified {0} ({1}, producer {2}).", plan.CarrierPath, plan.Context.TargetFramework, plan.Context.ProducerVersion);
        Log.LogMessage(MessageImportance.Low, "Type Generation binding: {0}; MVID {1}.", verified.ManifestContentHash, verified.AssemblyMvid);
    }
}
