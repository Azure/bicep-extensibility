// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Azure.Deployments.Extensibility.TypeGeneration.Manifest;
using Bicep.TypeGeneration.MSBuild.Artifacts;
using Bicep.TypeGeneration.MSBuild.Collection;
using Bicep.TypeGeneration.MSBuild.Production;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

internal static class ReferenceCollectionProbe
{
    public static void Run(string scenario, string directory)
    {
        var root = Path.Combine(directory, "Root.csproj");
        var child = Path.Combine(directory, "Child.csproj");
        File.WriteAllText(child, "<Project />");
        var reference = LiteralTaskItem.Create(child, new Dictionary<string, string>());
        var marked = ProjectReferenceRequests.Mark([reference], default);
        var local = Descriptor(directory, "Root");
        var dependency = Descriptor(directory, "Child");
        TaskItem[] Capture(ITaskItem[] ready, ITaskItem[]? missing = null, ITaskItem[]? configured = null,
            string build = "true", string ide = "", string continueOnError = "") =>
            ProjectReferenceRequests.Capture(marked, ready, missing ?? [], configured ?? marked, ";RemoveCommon", build, ide, continueOnError, default);
        TaskItem[] Select(ITaskItem[] requests, string build = "true", string ide = "", string continueOnError = "", bool supportsIde = false) =>
            ProjectReferenceRequests.Select(root, marked, requests, build, ide, continueOnError, supportsIde, default);
        TaskItem[] Validate(ITaskItem[] refs, params ManifestArtifactDescriptor[] values) =>
            ContributionCollection.ValidateChild(root, refs, values.Select(ManifestArtifactDescriptorItemCodec.Encode).ToArray(), "1.0.0", default);
        switch (scenario)
        {
            case "capture":
                var metadata = new Dictionary<string, string>
                {
                    ["Properties"] = "Configuration=Release;Extra=literal%3B",
                    ["AdditionalProperties"] = "SchemaFlavor=Public;EmptyProbe=",
                    ["UndefineProperties"] = "DropMe", ["GlobalPropertiesToRemove"] = "RemoveMe;",
                    ["SetConfiguration"] = "Configuration=Release", ["SetPlatform"] = "Platform=AnyCPU",
                    ["SetTargetFramework"] = "TargetFramework=net10.0", ["Targets"] = "Build", ["ToolsVersion"] = "Current",
                };
                var prepared = LiteralTaskItem.WithMetadata(marked[0], metadata);
                var snapshot = Capture([prepared]);
                prepared.SetMetadata("AdditionalProperties", "changed after capture");
                var selected = Select(snapshot);
                Check(selected.Length == 1 && selected[0].ItemSpec == child, "Selected request identity changed.");
                foreach (var pair in metadata) { Check(selected[0].GetMetadata(pair.Key) == pair.Value, "Changed metadata: " + pair.Key); }
                Check(selected[0].GetMetadata(ProjectReferenceRequests.EffectiveRemove) == "RemoveMe;;RemoveCommon", "Removal argument was reinterpreted.");
                Check(reference.GetMetadata(ProjectReferenceRequests.DirectId) == "", "Capture changed the input item.");
                Reject(() => ProjectReferenceRequests.Mark(marked, default), "reserved");
                var two = ProjectReferenceRequests.Mark([reference, reference], default);
                Check(two.Select(item => item.GetMetadata(ProjectReferenceRequests.DirectId)).SequenceEqual(["1", "2"]), "Same-path edges collapsed.");
                break;
            case "missing":
                Reject(() => Select(Capture([])), "normal prepared request");
                Reject(() => Select(Capture([], marked)), "normal prepared request");
                Reject(() => Select(Capture([marked[0], marked[0]])), "one normal prepared request");
                Reject(() => Select([]), "missing or unexpected");
                var lost = new TaskItem(marked[0]); lost.RemoveMetadata(ProjectReferenceRequests.DirectId);
                Reject(() => Select(Capture([lost])), "normal prepared request");
                var extra = new TaskItem(marked[0]); extra.SetMetadata(ProjectReferenceRequests.DirectId, "99");
                Reject(() => Select(Capture([marked[0], extra])), "missing or unexpected");
                File.Delete(child);
                Reject(() => Select(Capture(marked)), "existing");
                break;
            case "booleans":
                foreach (var value in new[] { "", "true", "TRUE", "false", "False" })
                {
                    var item = LiteralTaskItem.WithMetadata(marked[0], new Dictionary<string, string> { ["ReferenceOutputAssembly"] = value });
                    Check(Select(Capture([item])).Length == (value.Equals("false", StringComparison.OrdinalIgnoreCase) ? 0 : 1), "Wrong default reference boolean.");
                }
                foreach (var field in new[] { "ReferenceOutputAssembly", "BuildReference" })
                {
                    var item = LiteralTaskItem.WithMetadata(marked[0], new Dictionary<string, string> { [field] = "flase" });
                    Reject(() => Select(Capture([item])), field);
                }
                var excluded = LiteralTaskItem.WithMetadata(marked[0], new Dictionary<string, string> { ["ReferenceOutputAssembly"] = "false" });
                Check(Select(Capture([], [excluded], build: "false"), build: "false").Length == 0, "Excluded missing reference was traversed.");
                break;
            case "modes":
                Reject(() => Select(Capture(marked, build: "false")), "normal dependency Build");
                Reject(() => Select(Capture(marked), build: "false"), "normal dependency Build");
                Reject(() => Select(Capture(marked, ide: "true")), "normal dependency Build");
                Reject(() => Select(Capture(marked), continueOnError: "WarnAndContinue"), "normal dependency Build");
                foreach (var (field, value) in new[] { ("BuildReference", "false"), ("Targets", "GetTargetPath"), ("Targets", "Build;Other") })
                {
                    var item = LiteralTaskItem.WithMetadata(marked[0], new Dictionary<string, string> { [field] = value });
                    Reject(() => Select(Capture([item])), field == "Targets" ? "unsupported targets" : "BuildReference");
                }
                break;
            case "visual-studio":
                var ideRequests = Capture(marked, ide: "true");
                Check(Select(ideRequests, ide: "TRUE", supportsIde: true).Length == 1, "Supported IDE request was rejected.");
                Reject(() => Select(ideRequests, ide: "true"), "normal dependency Build");
                Reject(() => Select(ideRequests, supportsIde: true), "changed IDE scheduling mode");
                Reject(() => Select(Capture(marked), ide: "true", supportsIde: true), "changed IDE scheduling mode");
                Reject(() => Select(Capture(marked, build: "false", ide: "true"), ide: "true", supportsIde: true), "normal dependency Build");
                Reject(() => Select(ideRequests, build: "false", ide: "true", supportsIde: true), "normal dependency Build");
                Reject(() => Select(ideRequests, ide: "true", continueOnError: "WarnAndContinue", supportsIde: true), "normal dependency Build");
                Reject(() => Select(Capture(marked, ide: "invalid"), ide: "invalid", supportsIde: true), "normal dependency Build");
                var skipped = LiteralTaskItem.WithMetadata(marked[0], new Dictionary<string, string> { ["BuildReference"] = "false" });
                Reject(() => Select(Capture([skipped], ide: "true"), ide: "true", supportsIde: true), "BuildReference");
                break;
            case "responses":
                Reject(() => Validate([]), "exactly one");
                Reject(() => Validate([reference, reference], dependency), "exactly one");
                Reject(() => Validate([reference]), "no local");
                Reject(() => Validate([reference], local, dependency), "local contribution first");
                Reject(() => Validate([reference], dependency, dependency), "exactly one local");
                foreach (var (field, value) in new[] { ("TargetFramework", "netstandard2.0"), ("Configuration", "Debug"), ("Platform", "x64") })
                {
                    foreach (var source in new[] { "Set" + field, "Properties", "AdditionalProperties" })
                    {
                        var item = LiteralTaskItem.WithMetadata(reference, new Dictionary<string, string> { [source] = field + "=" + value });
                        Reject(() => Validate([item], dependency), field);
                    }
                }
                var overridden = LiteralTaskItem.WithMetadata(reference, new Dictionary<string, string>
                { ["SetConfiguration"] = "Configuration=Debug", ["Properties"] = "Configuration=Invalid", ["AdditionalProperties"] = "Configuration=Release" });
                Check(Validate([overridden], dependency).Length == 1, "Effective per-item scalar override was not preserved.");
                Reject(() => Validate([reference], dependency with { ProducerVersion = "2.0.0" }), "expected");
                Reject(() => Validate([reference], dependency with { BuildInstance = dependency.BuildInstance with { TargetFramework = "net9.0" } }), "netstandard2.0");
                Check(Validate([reference], dependency, local).Length == 2, "Valid descendants lost.");
                foreach (var field in DependencyFields)
                {
                    var item = ManifestArtifactDescriptorItemCodec.Encode(dependency);
                    item.RemoveMetadata(field);
                    Reject(() => ContributionCollection.ValidateChild(root, [reference], [item], "1.0.0", default), field);
                }
                break;
            case "combine":
                var combined = ContributionCollection.Combine(ManifestArtifactDescriptorItemCodec.Encode(local),
                    [ManifestArtifactDescriptorItemCodec.Encode(dependency), ManifestArtifactDescriptorItemCodec.Encode(dependency)], "1.0.0", default);
                Check(combined.Length == 2 && combined[0].GetMetadata("ProjectPath") == local.BuildInstance.ProjectPath, "Combined response is not local-first and unique.");
                foreach (var conflict in new[]
                {
                    dependency with { ManifestContentHash = "sha256:" + new string('b', 64) },
                    dependency with { AssemblyMvid = Guid.NewGuid() },
                    dependency with { PendingMarkerPath = Path.Combine(directory, "different.pending") },
                })
                {
                    Reject(() => ContributionCollection.Combine(ManifestArtifactDescriptorItemCodec.Encode(local),
                        [ManifestArtifactDescriptorItemCodec.Encode(dependency), ManifestArtifactDescriptorItemCodec.Encode(conflict)], "1.0.0", default),
                        conflict.PendingMarkerPath == dependency.PendingMarkerPath ? "field" : "different.pending");
                }
                var other = Descriptor(Path.Combine(directory, "variant"), "Child") with
                { BuildInstance = dependency.BuildInstance with { BuildVariantKey = "sha256:" + new string('1', 64) } };
                Check(Validate([reference], dependency, other).Length == 2, "Distinct property variants collapsed.");
                Reject(() => Validate([reference], dependency, other with { PendingMarkerPath = dependency.PendingMarkerPath }), "PendingMarkerPath");
                break;
            case "cancellation":
                var cancelled = new CancellationToken(canceled: true);
                Cancelled(() => ProjectReferenceRequests.Mark([reference], cancelled));
                Cancelled(() => ProjectReferenceRequests.Capture(marked, marked, [], marked, "", "true", "", "", cancelled));
                Cancelled(() => ProjectReferenceRequests.Select(root, marked, Capture(marked), "true", "", "", false, cancelled));
                Cancelled(() => ContributionCollection.Combine(ManifestArtifactDescriptorItemCodec.Encode(local), [], "1.0.0", cancelled));
                break;
            default: throw new ArgumentException("Unknown collection probe: " + scenario);
        }
    }

    private static ManifestArtifactDescriptor Descriptor(string directory, string name) => new(
        new(Path.Combine(directory, name + ".csproj"), "net10.0", "Release", "AnyCPU", null, "sha256:" + new string('0', 64)),
        1, "1.0.0", name, name + ", Version=1.0.0.0, Culture=neutral, PublicKeyToken=null",
        Path.Combine(directory, name + ".g.cs"), Path.Combine(directory, name + ".dll"), Path.Combine(directory, name + ".json"),
        Path.Combine(directory, name + ".pending"), "sha256:" + new string('a', 64), Guid.Parse("12345678-abcd-4567-abcd-123456789abc"));

    private static void Check(bool condition, string message) { if (!condition) { throw new InvalidOperationException(message); } }
    private static void Reject(Action action, string text)
    {
        try { action(); }
        catch (Exception error) when (error is ContributionArtifactException or BuildConfigurationException or TypeGenerationManifestException)
        {
            Check(error.Message.Contains(text, StringComparison.OrdinalIgnoreCase), $"Expected '{text}', received '{error.Message}'.");
            return;
        }
        throw new InvalidOperationException("Invalid collection input was accepted: " + text);
    }
    private static void Cancelled(Action action)
    {
        try { action(); }
        catch (OperationCanceledException) { return; }
        throw new InvalidOperationException("Cancelled collection operation succeeded.");
    }

    private static readonly string[] DependencyFields =
    [
        "ProjectPath", "TargetFramework", "Configuration", "Platform", "BuildVariantKey", "ProtocolVersion", "ProducerVersion",
        "AssemblyName", "AssemblyIdentity", "CarrierPath", "ImplementationAssemblyPath", "ProducerContextPath", "PendingMarkerPath", "ManifestContentHash", "AssemblyMvid",
    ];
}
