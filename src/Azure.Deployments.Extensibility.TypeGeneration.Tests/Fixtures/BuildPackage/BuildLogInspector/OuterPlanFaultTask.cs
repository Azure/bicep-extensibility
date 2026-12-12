// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Bicep.TypeGeneration.MSBuild.Production;
using Bicep.TypeGeneration.MSBuild.Tasks;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

public sealed class OuterPlanFaultTask : Microsoft.Build.Utilities.Task
{
    [Required] public ITaskItem[] Plans { get; set; } = [];
    [Required] public ITaskItem[] Dispatch { get; set; } = [];
    [Required] public string ProjectPath { get; set; } = "";
    [Required] public string Fault { get; set; } = "";

    public override bool Execute()
    {
        ITaskItem[] plans = Plans.Select(item => new TaskItem(item)).ToArray();
        var dispatch = Dispatch.Select(item => new TaskItem(item)).ToArray();
        switch (Fault)
        {
            case "missing": plans = plans.Skip(1).ToArray(); break;
            case "duplicate": plans = [plans[0], plans[0]]; break;
            case "project":
                var plan = OutputPlan.FromItem(plans[0]);
                plans[0] = (plan with { Context = plan.Context with { ProjectPath = Path.Combine(Path.GetDirectoryName(ProjectPath)!, "Other.csproj") } }).ToItem();
                break;
            case "framework": plans[0].SetMetadata("TargetFramework", "net9.0"); break;
            case "dispatch": dispatch[1].SetMetadata("AdditionalProperties", dispatch[0].GetMetadata("AdditionalProperties")); break;
            case "cancel": break;
            default: throw new ArgumentException("Unknown outer-plan fault: " + Fault);
        }
        var task = new BicepTypeGenerationValidateOuterBuildPlans
        { BuildEngine = BuildEngine, ProjectPath = ProjectPath, Plans = plans, DispatchProjects = dispatch };
        if (Fault == "cancel") { task.Cancel(); }
        return task.Execute();
    }
}
