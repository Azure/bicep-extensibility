// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Globalization;
using Bicep.TypeGeneration.MSBuild.Production;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

namespace Bicep.TypeGeneration.MSBuild.Collection;

internal static class ProjectReferenceRequests
{
    public const string DirectId = "BicepTypeGenerationDirectReferenceId";
    public const string EffectiveRemove = "BicepTypeGenerationEffectiveRemoveProperties";
    private const string Status = "BicepTypeGenerationRequestStatus";
    private const string BuildReferences = "BicepTypeGenerationRequestBuildReferences";
    private const string InsideVisualStudio = "BicepTypeGenerationRequestInsideVisualStudio";
    private const string ContinueOnError = "BicepTypeGenerationRequestContinueOnError";

    public static TaskItem[] Mark(ITaskItem[] references, CancellationToken cancellationToken)
    {
        var result = new TaskItem[references.Length];
        for (var index = 0; index < references.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var item = references[index];
            ProductionPaths.Check(!item.MetadataNames.Cast<string>().Any(name => name.StartsWith("BicepTypeGeneration", StringComparison.OrdinalIgnoreCase)),
                $"Reference '{item.ItemSpec}' supplies reserved Type Generation metadata.");
            result[index] = LiteralTaskItem.WithMetadata(item, new Dictionary<string, string>
            { [DirectId] = (index + 1).ToString(CultureInfo.InvariantCulture) });
        }
        return result;
    }

    public static TaskItem[] Capture(ITaskItem[] direct, ITaskItem[] prepared, ITaskItem[] missing, ITaskItem[] configured,
        string commonRemove, string buildReferences, string insideVisualStudio, string continueOnError, CancellationToken cancellationToken)
    {
        var ids = Index(direct, "captured direct edges");
        var readyById = prepared.ToLookup(item => item.GetMetadata(DirectId), StringComparer.Ordinal);
        var missingById = missing.ToLookup(item => item.GetMetadata(DirectId), StringComparer.Ordinal);
        var configuredById = configured.ToLookup(item => item.GetMetadata(DirectId), StringComparer.Ordinal);
        var result = new List<TaskItem>();
        foreach (var original in direct)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var id = original.GetMetadata(DirectId);
            var ready = readyById[id].ToArray();
            var absent = missingById[id].ToArray();
            var assigned = configuredById[id].ToArray();
            var status = ready.Length > 1 || absent.Length > 1 || assigned.Length > 1 || ready.Length + absent.Length > 1 ? "ambiguous" :
                ready.Length == 1 ? "ready" : absent.Length == 1 ? "missing" : "unresolved";
            var item = ready.FirstOrDefault() ?? absent.FirstOrDefault() ?? assigned.FirstOrDefault() ?? original;
            result.Add(Snapshot(item, status));
        }
        foreach (var unexpected in prepared.Concat(missing).Concat(configured)
            .Where(item => item.GetMetadata(DirectId).Length > 0 && !ids.ContainsKey(item.GetMetadata(DirectId))))
        {
            result.Add(Snapshot(unexpected, "unexpected"));
        }
        return result.ToArray();

        TaskItem Snapshot(ITaskItem item, string status) => LiteralTaskItem.WithMetadata(item, new Dictionary<string, string>
        {
            [Status] = status,
            [EffectiveRemove] = item.GetMetadata("GlobalPropertiesToRemove") + commonRemove,
            [BuildReferences] = buildReferences,
            [InsideVisualStudio] = insideVisualStudio,
            [ContinueOnError] = continueOnError,
        });
    }

    public static TaskItem[] Select(string projectPath, ITaskItem[] direct, ITaskItem[] requests, string buildReferences,
        string insideVisualStudio, string continueOnError, bool supportsVisualStudioBuild, CancellationToken cancellationToken)
    {
        var captured = Index(direct, "captured direct edges");
        var prepared = Index(requests, "captured reference requests");
        ProductionPaths.Check(captured.Count == prepared.Count && captured.Keys.All(prepared.ContainsKey),
            $"Project '{projectPath}' has missing or unexpected captured reference requests. A selected direct edge cannot disappear.");
        var selected = new List<TaskItem>();
        foreach (var original in direct)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var item = prepared[original.GetMetadata(DirectId)];
            var child = ProjectPath(item, projectPath);
            ProductionPaths.Check(ProductionPaths.Comparer.Equals(ProjectPath(original, projectPath), child),
                $"Captured reference '{original.ItemSpec}' changed project path to '{item.ItemSpec}'.");
            var status = item.GetMetadata(Status);
            ProductionPaths.Check(status is "ready" or "missing" or "unresolved",
                $"Cannot identify one normal prepared request for direct reference '{child}' (state '{status}').");
            if (!ReferenceBoolean(item, "ReferenceOutputAssembly")) { continue; }
            ProductionPaths.Check(status == "ready" && File.Exists(child),
                $"Selected direct reference '{child}' has no existing, identifiable normal prepared request (state '{status}').");
            ProductionPaths.Check(ReferenceBoolean(item, "BuildReference"), $"Selected reference '{child}' disables normal production with BuildReference=false.");
            RequireNormalMode(child, item.GetMetadata(BuildReferences), item.GetMetadata(InsideVisualStudio), item.GetMetadata(ContinueOnError), supportsVisualStudioBuild);
            RequireNormalMode(child, buildReferences, insideVisualStudio, continueOnError, supportsVisualStudioBuild);
            ProductionPaths.Check(item.GetMetadata(InsideVisualStudio).Equals("true", StringComparison.OrdinalIgnoreCase) ==
                insideVisualStudio.Equals("true", StringComparison.OrdinalIgnoreCase),
                $"Selected reference '{child}' changed IDE scheduling mode after normal reference preparation.");
            var targets = item.GetMetadata("Targets").Trim();
            ProductionPaths.Check(targets.Length == 0 || targets.Equals("Build", StringComparison.OrdinalIgnoreCase),
                $"Selected reference '{child}' replaces normal Build with unsupported targets '{targets}'.");
            selected.Add(new TaskItem(item));
        }
        return selected.ToArray();
    }

    public static string ProjectPath(ITaskItem reference, string referencingProject) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(ProductionPaths.Required(reference.ItemSpec, "referenced project"),
            Path.GetDirectoryName(referencingProject)!));

    private static Dictionary<string, ITaskItem> Index(ITaskItem[] items, string context)
    {
        var result = new Dictionary<string, ITaskItem>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            var id = item.GetMetadata(DirectId);
            ProductionPaths.Check(int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var value) &&
                value > 0 && value.ToString(CultureInfo.InvariantCulture) == id && result.TryAdd(id, item),
                $"Invalid or repeated direct-reference identifier '{id}' for '{item.ItemSpec}' in {context}.");
        }
        return result;
    }

    private static bool ReferenceBoolean(ITaskItem item, string field)
    {
        var value = item.GetMetadata(field);
        ProductionPaths.Check(value.Length == 0 || value.Equals("true", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("false", StringComparison.OrdinalIgnoreCase), $"Reference '{item.ItemSpec}' has invalid {field}='{value}'.");
        return value.Length == 0 || bool.Parse(value);
    }

    private static void RequireNormalMode(string child, string buildReferences, string insideVisualStudio, string continueOnError,
        bool supportsVisualStudioBuild)
    {
        ProductionPaths.Check(buildReferences.Equals("true", StringComparison.OrdinalIgnoreCase) &&
            (insideVisualStudio.Length == 0 || insideVisualStudio.Equals("false", StringComparison.OrdinalIgnoreCase) ||
                (supportsVisualStudioBuild && insideVisualStudio.Equals("true", StringComparison.OrdinalIgnoreCase))) &&
            (continueOnError.Length == 0 || continueOnError.Equals("false", StringComparison.OrdinalIgnoreCase) ||
                continueOnError.Equals("ErrorAndStop", StringComparison.OrdinalIgnoreCase)),
            $"Selected reference '{child}' requires successful normal dependency Build requests in this session. " +
            "Use dotnet build or supported VS2026 Build with BuildProjectReferences=true and without ContinueOnError. " +
            "Each selected child must complete normal Build in the current session.");
    }
}
