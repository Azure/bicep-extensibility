// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Bicep.TypeGeneration.MSBuild.Tasks;
using Microsoft.Build.Framework;

public sealed class VerificationFaultTask : Microsoft.Build.Utilities.Task
{
    [Required] public ITaskItem Plan { get; set; } = null!;
    [Required] public string ProjectPath { get; set; } = "";
    [Required] public string ExpectedStampBase64 { get; set; } = "";
    [Required] public ITaskItem[] IntermediateAssembly { get; set; } = [];
    [Required] public string Stage { get; set; } = "";

    public override bool Execute()
    {
        var task = new BicepTypeGenerationVerifyContribution
        {
            BuildEngine = BuildEngine, ProjectPath = ProjectPath, Plan = Plan,
            ExpectedStampBase64 = ExpectedStampBase64, Prepared = true, IntermediateAssembly = IntermediateAssembly,
        };
        task.Checkpoint = stage =>
        {
            if (stage == Stage || Stage == "Cancel" && stage == "Verified")
            {
                Log.LogMessage(MessageImportance.High, "TGTEST_CHECKPOINT|{0}", stage);
                if (Stage == "Cancel") { task.Cancel(); }
                else { throw new IOException("Injected failure at " + stage + "."); }
            }
        };
        var succeeded = task.Execute();
        if (task.VerifiedArtifact is not null) { throw new InvalidOperationException("The failing verifier exposed a success item."); }
        return succeeded;
    }
}
