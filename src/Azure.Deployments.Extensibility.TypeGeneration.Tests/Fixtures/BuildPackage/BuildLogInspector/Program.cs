// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Text.Json;
using Microsoft.Build.Framework;
using Microsoft.Build.Logging;

if (args[0] == "readonly")
{
    File.SetAttributes(args[1], File.GetAttributes(args[1]) | FileAttributes.ReadOnly);
    return;
}

var tasks = new Dictionary<string, int>(StringComparer.Ordinal);
var targets = new Dictionary<string, int>(StringComparer.Ordinal);
var skipped = new Dictionary<string, int>(StringComparer.Ordinal);
var nodes = new HashSet<int>();
var source = new BinaryLogReplayEventSource();
source.TaskStarted += (_, item) =>
{
    tasks[item.TaskName] = tasks.GetValueOrDefault(item.TaskName) + 1;
    if (item.BuildEventContext is { } context) { nodes.Add(context.NodeId); }
};
source.TargetStarted += (_, item) => targets[item.TargetName] = targets.GetValueOrDefault(item.TargetName) + 1;
source.AnyEventRaised += (_, item) =>
{
    if (item is TargetSkippedEventArgs target)
    {
        skipped[target.TargetName] = skipped.GetValueOrDefault(target.TargetName) + 1;
    }
};
source.Replay(args[0]);
using var output = Console.OpenStandardOutput();
JsonSerializer.Serialize(output, new { Tasks = tasks, Targets = targets, SkippedTargets = skipped, Nodes = nodes.Order().ToArray() });
