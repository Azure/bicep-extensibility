// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Immutable;
using Azure.Deployments.Extensibility.TypeGeneration.Manifest;
using Bicep.TypeGeneration.MSBuild.Production;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

namespace Bicep.TypeGeneration.MSBuild.Artifacts;

internal sealed record ProjectBuildInstanceKey(
    string ProjectPath, string TargetFramework, string Configuration, string Platform,
    string? RuntimeIdentifier, string BuildVariantKey)
{
    public static ProjectBuildInstanceKey From(TypeGenerationBuildContext context) => new(context.ProjectPath, context.TargetFramework,
        context.Configuration, context.Platform, context.RuntimeIdentifier, context.BuildVariantKey);

    public string Describe() => $"'{ProjectPath}' (TFM={TargetFramework}, Configuration={Configuration}, Platform={Platform}, " +
        $"RID={RuntimeIdentifier ?? "<unset>"}, Variant={BuildVariantKey})";
}

internal sealed class ProjectBuildInstanceComparer : IEqualityComparer<ProjectBuildInstanceKey>, IComparer<ProjectBuildInstanceKey>
{
    public static ProjectBuildInstanceComparer Instance { get; } = new();
    public bool Equals(ProjectBuildInstanceKey? left, ProjectBuildInstanceKey? right) => Compare(left, right) == 0;
    public int GetHashCode(ProjectBuildInstanceKey value) => HashCode.Combine(ProductionPaths.Comparer.GetHashCode(value.ProjectPath),
        value.TargetFramework, value.Configuration, value.Platform, value.RuntimeIdentifier, value.BuildVariantKey);
    public int Compare(ProjectBuildInstanceKey? left, ProjectBuildInstanceKey? right)
    {
        if (ReferenceEquals(left, right)) { return 0; }
        if (left is null) { return -1; }
        if (right is null) { return 1; }
        var path = ProductionPaths.Comparer.Compare(left.ProjectPath, right.ProjectPath);
        if (path != 0) { return path; }
        foreach (var pair in new[]
        {
            (left.TargetFramework, right.TargetFramework), (left.Configuration, right.Configuration),
            (left.Platform, right.Platform), (left.RuntimeIdentifier, right.RuntimeIdentifier), (left.BuildVariantKey, right.BuildVariantKey),
        })
        {
            var result = StringComparer.Ordinal.Compare(pair.Item1, pair.Item2);
            if (result != 0) { return result; }
        }
        return 0;
    }
}

internal sealed record ManifestArtifactDescriptor(
    ProjectBuildInstanceKey BuildInstance, int ProtocolVersion, string ProducerVersion,
    string AssemblyName, string AssemblyIdentity, string CarrierPath, string ImplementationAssemblyPath,
    string ProducerContextPath, string PendingMarkerPath, string ManifestContentHash, Guid AssemblyMvid)
{
    public TypeGenerationBuildContext Context => new(ProducerVersion, BuildInstance.ProjectPath, BuildInstance.TargetFramework,
        BuildInstance.Configuration, BuildInstance.Platform, BuildInstance.RuntimeIdentifier, BuildInstance.BuildVariantKey);
    public IEnumerable<(string Role, string Path)> OwnedFiles =>
        [(nameof(CarrierPath), CarrierPath), (nameof(ImplementationAssemblyPath), ImplementationAssemblyPath),
         (nameof(ProducerContextPath), ProducerContextPath), (nameof(PendingMarkerPath), PendingMarkerPath)];
    public IEnumerable<string> OwnedPaths => OwnedFiles.Select(value => value.Path);

    public ManifestArtifactDescriptor Normalize(string expectedVersion)
    {
        TypeGenerationManifestChecks.Digest(ManifestContentHash, "/descriptor/manifestContentHash");
        Require(ProtocolVersion == 1, "The selected descriptor must use protocol 1.");
        Require(AssemblyMvid != Guid.Empty, "The selected descriptor has an empty MVID.");
        var result = this with
        {
            BuildInstance = BuildInstance with { ProjectPath = NormalizePath(BuildInstance.ProjectPath) },
            CarrierPath = NormalizePath(CarrierPath), ImplementationAssemblyPath = NormalizePath(ImplementationAssemblyPath),
            ProducerContextPath = NormalizePath(ProducerContextPath), PendingMarkerPath = NormalizePath(PendingMarkerPath),
        };
        result.Context.Validate(expectedVersion);
        TypeGenerationManifestChecks.Producer(result.Context.WithAssembly(AssemblyName, AssemblyIdentity));
        Require(result.OwnedPaths.Distinct(ProductionPaths.Comparer).Count() == 4, "A descriptor's owned artifact paths overlap.");
        Require(!result.OwnedPaths.Contains(result.BuildInstance.ProjectPath, ProductionPaths.Comparer), "A descriptor artifact overlaps its project file.");
        return result;
    }

    internal static string NormalizePath(string path)
    {
        TypeGenerationManifestChecks.Text(path, "/descriptor/path", nonempty: true);
        Require(Path.IsPathFullyQualified(path), $"Descriptor path '{path}' must be absolute.");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    internal static void Require(bool condition, string message)
    {
        if (!condition) { throw new ContributionArtifactException(message); }
    }
}

internal static class ManifestArtifactDescriptorItemCodec
{
    public static TaskItem Encode(ManifestArtifactDescriptor descriptor)
    {
        var value = descriptor.Normalize(descriptor.ProducerVersion);
        Dictionary<string, string> fields = new(StringComparer.Ordinal)
        {
            ["ProjectPath"] = value.BuildInstance.ProjectPath, ["TargetFramework"] = value.BuildInstance.TargetFramework,
            ["Configuration"] = value.BuildInstance.Configuration, ["Platform"] = value.BuildInstance.Platform,
            ["RuntimeIdentifier"] = value.BuildInstance.RuntimeIdentifier ?? "", ["BuildVariantKey"] = value.BuildInstance.BuildVariantKey,
            ["ProtocolVersion"] = "1", ["ProducerVersion"] = value.ProducerVersion,
            ["AssemblyName"] = value.AssemblyName, ["AssemblyIdentity"] = value.AssemblyIdentity,
            ["CarrierPath"] = value.CarrierPath, ["ImplementationAssemblyPath"] = value.ImplementationAssemblyPath,
            ["ProducerContextPath"] = value.ProducerContextPath, ["PendingMarkerPath"] = value.PendingMarkerPath,
            ["ManifestContentHash"] = value.ManifestContentHash, ["AssemblyMvid"] = value.AssemblyMvid.ToString("D"),
        };
        return LiteralTaskItem.Create(value.CarrierPath, fields);
    }

    public static ManifestArtifactDescriptor Decode(ITaskItem item, string expectedVersion)
    {
        ArgumentNullException.ThrowIfNull(item);
        string Field(string name) => ProductionPaths.Required(item.GetMetadata(name), "descriptor " + name);
        var rid = item.GetMetadata("RuntimeIdentifier");
        ManifestArtifactDescriptor.Require(Field("ProtocolVersion") == "1", "Descriptor protocol must be the decimal string '1'.");
        var mvidText = Field("AssemblyMvid");
        ManifestArtifactDescriptor.Require(Guid.TryParseExact(mvidText, "D", out var mvid) &&
            mvid != Guid.Empty && mvid.ToString("D") == mvidText, "Descriptor MVID must be a nonempty lowercase D-format GUID.");
        var descriptor = new ManifestArtifactDescriptor(
            new(Field("ProjectPath"), Field("TargetFramework"), Field("Configuration"), Field("Platform"), rid.Length == 0 ? null : rid, Field("BuildVariantKey")),
            1, Field("ProducerVersion"), Field("AssemblyName"), Field("AssemblyIdentity"),
            Field("CarrierPath"), Field("ImplementationAssemblyPath"), Field("ProducerContextPath"), Field("PendingMarkerPath"),
            Field("ManifestContentHash"), mvid).Normalize(expectedVersion);
        ManifestArtifactDescriptor.Require(ProductionPaths.Comparer.Equals(ManifestArtifactDescriptor.NormalizePath(item.ItemSpec), descriptor.CarrierPath),
            "Descriptor ItemSpec must identify the same file as CarrierPath.");
        return descriptor;
    }
}

internal sealed record CollectedContributionArtifacts(ManifestArtifactDescriptor Root, ImmutableArray<ManifestArtifactDescriptor> All);

internal static class ManifestArtifactSetValidator
{
    public static ImmutableArray<ManifestArtifactDescriptor> ValidateAndDeduplicate(
        CollectedContributionArtifacts selected, ProjectBuildInstanceKey currentRoot, string expectedVersion,
        bool includeProjectReferences, CancellationToken cancellationToken = default)
    {
        ManifestArtifactDescriptor.Require(!selected.All.IsDefaultOrEmpty, "A complete selection including the root is required.");
        var root = selected.Root.Normalize(expectedVersion);
        var expectedRoot = currentRoot with { ProjectPath = ManifestArtifactDescriptor.NormalizePath(currentRoot.ProjectPath) };
        ManifestArtifactDescriptor.Require(ProjectBuildInstanceComparer.Instance.Equals(root.BuildInstance, expectedRoot),
            "The explicit root descriptor does not identify the current root build instance.");
        var byInstance = new Dictionary<ProjectBuildInstanceKey, ManifestArtifactDescriptor>(ProjectBuildInstanceComparer.Instance);
        var paths = new Dictionary<string, (ManifestArtifactDescriptor Descriptor, string Role)>(ProductionPaths.Comparer);
        foreach (var item in selected.All)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ManifestArtifactDescriptor.Require(item is not null, "A selected descriptor cannot be null.");
            var descriptor = item!.Normalize(expectedVersion);
            if (byInstance.TryGetValue(descriptor.BuildInstance, out var previous))
            {
                var difference = Difference(previous, descriptor);
                if (difference is { } mismatch)
                {
                    throw new ContributionArtifactException($"Conflicting descriptors for {descriptor.BuildInstance.Describe()}: " +
                        $"field '{mismatch.Field}' differs: '{mismatch.Left}' versus '{mismatch.Right}'. " +
                        $"Selected carriers: '{previous.CarrierPath}' and '{descriptor.CarrierPath}'.");
                }
                if (StringComparer.Ordinal.Compare(Spelling(descriptor), Spelling(previous)) < 0) { byInstance[descriptor.BuildInstance] = descriptor; }
                continue;
            }
            foreach (var (role, path) in descriptor.OwnedFiles)
            {
                if (paths.TryGetValue(path, out var owner))
                {
                    throw new ContributionArtifactException($"Selected artifact path '{path}' is shared by {owner.Descriptor.BuildInstance.Describe()} " +
                        $"as {owner.Role} and {descriptor.BuildInstance.Describe()} as {role}. Configure isolated producer outputs.");
                }
                paths.Add(path, (descriptor, role));
            }
            byInstance.Add(descriptor.BuildInstance, descriptor);
        }
        ManifestArtifactDescriptor.Require(byInstance.TryGetValue(root.BuildInstance, out var actualRoot) && Equivalent(root, actualRoot),
            "The explicit root is missing from, or conflicts with, the selected descriptor set.");
        ManifestArtifactDescriptor.Require(includeProjectReferences || byInstance.Count == 1, "Root-only generation cannot accept additional producers.");
        return byInstance.Values.OrderBy(value => value.BuildInstance, ProjectBuildInstanceComparer.Instance).ToImmutableArray();
    }

    internal static bool Equivalent(ManifestArtifactDescriptor left, ManifestArtifactDescriptor right) => Difference(left, right) is null;

    private static (string Field, string Left, string Right)? Difference(ManifestArtifactDescriptor left, ManifestArtifactDescriptor right)
    {
        if (!ProjectBuildInstanceComparer.Instance.Equals(left.BuildInstance, right.BuildInstance))
        { return (nameof(left.BuildInstance), left.BuildInstance.Describe(), right.BuildInstance.Describe()); }
        if (left.ProtocolVersion != right.ProtocolVersion)
        { return (nameof(left.ProtocolVersion), left.ProtocolVersion.ToString(System.Globalization.CultureInfo.InvariantCulture), right.ProtocolVersion.ToString(System.Globalization.CultureInfo.InvariantCulture)); }
        if (left.ProducerVersion != right.ProducerVersion) { return (nameof(left.ProducerVersion), left.ProducerVersion, right.ProducerVersion); }
        if (!string.Equals(left.AssemblyName, right.AssemblyName, StringComparison.OrdinalIgnoreCase)) { return (nameof(left.AssemblyName), left.AssemblyName, right.AssemblyName); }
        if (!ContributionArtifactVerifier.SameAssembly(left.AssemblyIdentity, right.AssemblyIdentity)) { return (nameof(left.AssemblyIdentity), left.AssemblyIdentity, right.AssemblyIdentity); }
        if (left.ManifestContentHash != right.ManifestContentHash) { return (nameof(left.ManifestContentHash), left.ManifestContentHash, right.ManifestContentHash); }
        if (left.AssemblyMvid != right.AssemblyMvid) { return (nameof(left.AssemblyMvid), left.AssemblyMvid.ToString("D"), right.AssemblyMvid.ToString("D")); }
        foreach (var pair in left.OwnedFiles.Zip(right.OwnedFiles))
        {
            if (!ProductionPaths.Comparer.Equals(pair.First.Path, pair.Second.Path)) { return (pair.First.Role, pair.First.Path, pair.Second.Path); }
        }
        return null;
    }

    private static string Spelling(ManifestArtifactDescriptor value) =>
        string.Join("\0", new[] { value.BuildInstance.ProjectPath }.Concat(value.OwnedPaths).Append(value.AssemblyIdentity).Append(value.AssemblyName));
}
