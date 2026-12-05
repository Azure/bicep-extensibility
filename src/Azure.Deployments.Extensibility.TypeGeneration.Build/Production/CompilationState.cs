// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Text;
using Bicep.TypeGeneration.MSBuild.Artifacts;
using Microsoft.Build.Utilities;

namespace Bicep.TypeGeneration.MSBuild.Production;

internal static class CompilationState
{
    internal static readonly byte[] PendingBytes = Encoding.UTF8.GetBytes("Bicep.TypeGeneration.PendingCompilation.v1\n");

    public static string? Prepare(OutputPlan plan, byte[] stamp, CancellationToken cancellationToken, Action<string>? checkpoint = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var previousPending = File.Exists(plan.PendingMarkerPath);
        if (previousPending) { _ = File.ReadAllBytes(plan.PendingMarkerPath); }
        var changed = !File.Exists(plan.ProducerContextPath) || !File.ReadAllBytes(plan.ProducerContextPath).AsSpan().SequenceEqual(stamp);
        Directory.CreateDirectory(plan.StateDirectory);
        File.WriteAllBytes(plan.PendingMarkerPath, PendingBytes);
        checkpoint?.Invoke("Pending");
        cancellationToken.ThrowIfCancellationRequested();
        if (previousPending || changed) { DeleteIfPresent(plan.CarrierPath); }
        checkpoint?.Invoke("Invalidated");
        cancellationToken.ThrowIfCancellationRequested();
        if (changed)
        {
            var temporary = Path.Combine(plan.StateDirectory, "producer-context." + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                File.WriteAllBytes(temporary, stamp);
                cancellationToken.ThrowIfCancellationRequested();
                File.Move(temporary, plan.ProducerContextPath, overwrite: true);
            }
            finally
            {
                File.Delete(temporary);
            }
        }
        checkpoint?.Invoke("Stamped");
        cancellationToken.ThrowIfCancellationRequested();
        Directory.CreateDirectory(plan.GeneratedSourceDirectory);
        return previousPending ? "previous pending compilation" : changed ? "missing or changed producer context" : null;
    }

    public static void RequireOpen(OutputPlan plan, byte[] stamp)
    {
        ProductionPaths.Check(File.Exists(plan.PendingMarkerPath) &&
            File.ReadAllBytes(plan.PendingMarkerPath).AsSpan().SequenceEqual(PendingBytes), "The current compilation attempt is not open.");
        ProductionPaths.Check(File.Exists(plan.ProducerContextPath) &&
            File.ReadAllBytes(plan.ProducerContextPath).AsSpan().SequenceEqual(stamp), "The context stamp does not match the current prepared attempt.");
    }

    public static void DeleteIfPresent(string path)
    {
        try { File.Delete(path); }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    public static TaskItem Descriptor(OutputPlan plan, VerifiedContributionArtifact verified)
    {
        ProductionPaths.Check(ProductionPaths.Comparer.Equals(plan.CarrierPath, verified.CarrierPath) &&
            ProductionPaths.Comparer.Equals(plan.ImplementationAssemblyPath, verified.ImplementationAssemblyPath),
            "The verified artifact does not belong to the selected output plan.");
        var project = verified.Header.Project;
        var item = new TaskItem(plan.CarrierPath);
        Dictionary<string, string> metadata = new(StringComparer.Ordinal)
        {
            ["ProjectPath"] = project.ProjectPath,
            ["TargetFramework"] = project.TargetFramework,
            ["Configuration"] = project.Configuration,
            ["Platform"] = project.Platform,
            ["RuntimeIdentifier"] = project.RuntimeIdentifier ?? "",
            ["BuildVariantKey"] = project.BuildVariantKey,
            ["ProtocolVersion"] = verified.Header.ProtocolVersion.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["ProducerVersion"] = verified.Header.ProducerVersion,
            ["AssemblyName"] = project.AssemblyName,
            ["AssemblyIdentity"] = project.AssemblyIdentity,
            ["CarrierPath"] = verified.CarrierPath,
            ["ImplementationAssemblyPath"] = verified.ImplementationAssemblyPath,
            ["ProducerContextPath"] = plan.ProducerContextPath,
            ["PendingMarkerPath"] = plan.PendingMarkerPath,
            ["ManifestContentHash"] = verified.ManifestContentHash,
            ["AssemblyMvid"] = verified.AssemblyMvid.ToString("D"),
        };
        foreach (var pair in metadata) { item.SetMetadata(pair.Key, pair.Value); }
        return item;
    }
}
