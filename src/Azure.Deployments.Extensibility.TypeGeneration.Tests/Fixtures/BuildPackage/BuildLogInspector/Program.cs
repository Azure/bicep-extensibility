// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Build.Framework;
using Microsoft.Build.Logging;
using Azure.Deployments.Extensibility.TypeGeneration.Backend;
using Azure.Deployments.Extensibility.TypeGeneration.Semantics;
using Azure.Deployments.Extensibility.TypeGeneration.Manifest;
using Bicep.TypeGeneration.MSBuild.Publication;

if (args[0] == "process-output")
{
    using var probeOutput = Console.OpenStandardOutput();
    using var probeError = Console.OpenStandardError();
    await probeOutput.WriteAsync(Encoding.UTF8.GetBytes(new string('o', 131072)));
    await probeError.WriteAsync(Encoding.UTF8.GetBytes(new string('e', 131072)));
    return;
}

if (args[0] == "process-inherited-output")
{
    using var child = new Process { StartInfo = new("dotnet") { UseShellExecute = false } };
    foreach (var argument in new[] { typeof(GraphObserver).Assembly.Location, "process-hold-output", args[1] })
    {
        child.StartInfo.ArgumentList.Add(argument);
    }
    child.Start();
    File.WriteAllText(Path.Combine(args[1], "child.pid"), child.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
    return;
}

if (args[0] == "process-hold-output")
{
    var release = Path.Combine(args[1], "release");
    var started = Stopwatch.GetTimestamp();
    while (!File.Exists(release) && Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(30))
    {
        await Task.Delay(25);
    }
    if (!File.Exists(release)) { throw new TimeoutException("The inherited-output probe was not released."); }
    return;
}

if (args[0] == "descriptor-check")
{
    DescriptorCodecProbe.Run(Path.GetFullPath(args[1]));
    return;
}

if (args[0] == "collection-check")
{
    ReferenceCollectionProbe.Run(args[1], Path.GetFullPath(args[2]));
    return;
}

if (args[0] == "artifact-info")
{
    var bytes = File.ReadAllBytes(args[1]);
    var carrier = TypeGenerationManifestCarrier.Read(bytes);
    using var infoOutput = Console.OpenStandardOutput();
    JsonSerializer.Serialize(infoOutput, new { CarrierBytes = bytes.Length, PayloadBytes = carrier.PayloadUtf8.Length, carrier.DeclaredContentHash });
    return;
}

if (args[0] == "readonly")
{
    File.SetAttributes(args[1], File.GetAttributes(args[1]) | FileAttributes.ReadOnly);
    return;
}

if (args[0] == "publish-crash")
{
    var directory = Path.GetFullPath(args[1]);
    var owner = new PackageOutputSlot(Path.Combine(directory, "Root.csproj"), "net10.0", Path.Combine(directory, "obj"));
    var destination = Path.GetFullPath(args[2]);
    var stage = Enum.Parse<PackagePublicationStage>(args[3]);
    var publisher = new RootPackagePublisher(current => { if (current == stage) { Environment.Exit(73); } });
    var package = new TypeGenerationPackageGenerator().Generate(new ExtensionTypeSemanticModel { Name = "Example", Version = "crash", ResourceTypes = [] }).Package!;
    await publisher.PublishAsync(new(owner, destination, [], ["net10.0"]), package);
    throw new InvalidOperationException("The requested interruption checkpoint was not reached.");
}

var tasks = new Dictionary<string, int>(StringComparer.Ordinal);
var targets = new Dictionary<string, int>(StringComparer.Ordinal);
var skipped = new Dictionary<string, int>(StringComparer.Ordinal);
var nodes = new HashSet<int>();
var taskEvents = new List<object>();
var queryReturns = new List<object>();
var skippedEvents = new List<object>();
var taskContexts = new Dictionary<string, (string Name, string Project)>();
var childParameters = new List<object>();
var recoverableReadErrors = new List<object>();
var graphObservations = new List<JsonElement>();
var rootStages = new List<JsonElement>();
var taskStarts = new Dictionary<string, DateTime>();
var targetStarts = new Dictionary<string, DateTime>();
var taskDurations = new List<object>();
var targetDurations = new List<object>();
var source = new BinaryLogReplayEventSource { AllowForwardCompatibility = args.Skip(1).Contains("--allow-forward-compatible", StringComparer.Ordinal) };
source.RecoverableReadError += error => recoverableReadErrors.Add(new { ErrorType = error.ErrorType.ToString(), RecordKind = error.RecordKind.ToString() });
source.TaskStarted += (_, item) =>
{
    tasks[item.TaskName] = tasks.GetValueOrDefault(item.TaskName) + 1;
    if (item.BuildEventContext is { } context) { nodes.Add(context.NodeId); }
    if (item.BuildEventContext is { } taskContext)
    {
        taskContexts[ContextKey(taskContext)] = (item.TaskName, item.ProjectFile);
        taskStarts[ContextKey(taskContext)] = item.Timestamp;
    }
    if (item.TaskName == "Csc" || item.TaskName.StartsWith("BicepTypeGeneration", StringComparison.Ordinal))
    {
        taskEvents.Add(new { Name = item.TaskName, Project = item.ProjectFile, Node = item.BuildEventContext?.NodeId, Time = item.Timestamp });
    }
};
source.TaskFinished += (_, item) =>
{
    if (item.BuildEventContext is { } context && taskStarts.TryGetValue(ContextKey(context), out var start) &&
        (item.TaskName == "Csc" || item.TaskName.StartsWith("BicepTypeGeneration", StringComparison.Ordinal)))
    {
        taskDurations.Add(new { Name = item.TaskName, Project = item.ProjectFile, Node = context.NodeId, item.Succeeded,
            Milliseconds = (item.Timestamp - start).TotalMilliseconds });
    }
};
source.TargetStarted += (_, item) =>
{
    targets[item.TargetName] = targets.GetValueOrDefault(item.TargetName) + 1;
    if (item.BuildEventContext is { } context) { targetStarts[ContextKey(context)] = item.Timestamp; }
};
source.AnyEventRaised += (_, item) =>
{
    if (item is TaskParameterEventArgs { Kind: TaskParameterMessageKind.TaskInput, BuildEventContext: { } context } parameter &&
        taskContexts.TryGetValue(ContextKey(context), out var task) && task.Name == "BicepTypeGenerationValidateChildResponse")
    {
        childParameters.Add(new { Context = ContextKey(context), task.Project,
            Parameter = string.IsNullOrEmpty(parameter.ParameterName) ? parameter.ItemType : parameter.ParameterName,
            Items = parameter.Items.OfType<ITaskItem>().Select(GraphObserver.Describe).ToArray() });
    }
    if (item is TargetSkippedEventArgs target)
    {
        skipped[target.TargetName] = skipped.GetValueOrDefault(target.TargetName) + 1;
        if (target.TargetName.Contains("BicepTypeGeneration", StringComparison.Ordinal))
        {
            skippedEvents.Add(new { Name = target.TargetName, Project = target.ProjectFile,
                Node = target.BuildEventContext?.NodeId, Reason = target.SkipReason.ToString() });
        }
    }
};
source.MessageRaised += (_, item) =>
{
    if (item.Message?.StartsWith("TGGRAPH|", StringComparison.Ordinal) == true)
    {
        using var document = JsonDocument.Parse(item.Message["TGGRAPH|".Length..]);
        graphObservations.Add(document.RootElement.Clone());
    }
    if (item.Message?.StartsWith("TGSTAGE|", StringComparison.Ordinal) == true)
    {
        using var document = JsonDocument.Parse(item.Message["TGSTAGE|".Length..]);
        rootStages.Add(document.RootElement.Clone());
    }
};
source.TargetFinished += (_, item) =>
{
    if (item.BuildEventContext is { } context && targetStarts.TryGetValue(ContextKey(context), out var start) &&
        item.TargetName.Contains("BicepTypeGeneration", StringComparison.Ordinal))
    {
        targetDurations.Add(new { Name = item.TargetName, Project = item.ProjectFile, Node = context.NodeId, item.Succeeded,
            Milliseconds = (item.Timestamp - start).TotalMilliseconds });
    }
    if (item.TargetName is "GetBicepTypeGenerationContributionArtifacts" or "QueryBicepTypeGenerationDirectReferenceArtifacts")
    {
        queryReturns.Add(new { Name = item.TargetName, Project = item.ProjectFile, Node = item.BuildEventContext?.NodeId,
            item.Succeeded, Items = item.TargetOutputs?.Cast<ITaskItem>().Select(GraphObserver.Describe).ToArray() ?? [] });
    }
};
source.Replay(args[0]);
using var output = Console.OpenStandardOutput();
JsonSerializer.Serialize(output, new { Tasks = tasks, Targets = targets, SkippedTargets = skipped, Nodes = nodes.Order().ToArray(),
    TaskEvents = taskEvents, QueryReturns = queryReturns, SkippedEvents = skippedEvents, ChildParameters = childParameters, GraphObservations = graphObservations,
    TaskDurations = taskDurations, TargetDurations = targetDurations, RootStages = rootStages,
    source.FileFormatVersion, source.MinimumReaderVersion, source.FormatVersionMismatchWarning, RecoverableReadErrors = recoverableReadErrors });

static string ContextKey(BuildEventContext context) => $"{context.NodeId}/{context.ProjectContextId}/{context.TargetId}/{context.TaskId}";
