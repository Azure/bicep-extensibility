// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Azure.Deployments.Extensibility.TypeGeneration;
using Azure.Deployments.Extensibility.TypeGeneration.Manifest;

namespace Bicep.TypeGeneration.MSBuild.Artifacts;

internal sealed class ContributionArtifactException(string message, Exception? inner = null) : Exception(message, inner);

internal sealed record AssemblyManifestMarker(string AssemblyName, string AssemblyIdentity, Guid AssemblyMvid, string ManifestContentHash);

internal sealed record VerifiedContributionArtifact(
    TypeGenerationManifestHeader Header, string CarrierPath, string ImplementationAssemblyPath,
    string ManifestContentHash, Guid AssemblyMvid);

internal static class AssemblyManifestMarkerReader
{
    public static AssemblyManifestMarker Read(Stream stream, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
            Check(pe.HasMetadata && pe.PEHeaders.CorHeader is not null, "Expected a managed implementation PE.");
            var metadata = pe.GetMetadataReader();
            Check(metadata.IsAssembly, "A netmodule cannot supply an assembly contribution.");
            var definition = metadata.GetAssemblyDefinition();
            var mvid = metadata.GetGuid(metadata.GetModuleDefinition().Mvid);
            Check(mvid != Guid.Empty, "The implementation module has an empty MVID.");
            var identity = new AssemblyName
            {
                Name = metadata.GetString(definition.Name),
                Version = definition.Version,
                CultureName = definition.Culture.IsNil ? "" : metadata.GetString(definition.Culture),
                Flags = (AssemblyNameFlags)(definition.Flags & AssemblyFlags.Retargetable),
                ContentType = (definition.Flags & AssemblyFlags.WindowsRuntime) != 0 ? AssemblyContentType.WindowsRuntime : AssemblyContentType.Default,
            };
            if (definition.PublicKey.IsNil) { identity.SetPublicKeyToken([]); }
            else { identity.SetPublicKey(metadata.GetBlobBytes(definition.PublicKey)); }

            string? hash = null;
            foreach (var handle in definition.GetCustomAttributes())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var attribute = metadata.GetCustomAttribute(handle);
                var type = ConstructorType(metadata, attribute.Constructor);
                if (type is null) { continue; }
                if (type.Value.Namespace == "System.Runtime.CompilerServices" && type.Value.Name == "ReferenceAssemblyAttribute")
                {
                    throw new ContributionArtifactException("A reference assembly cannot replace the selected implementation assembly.");
                }
                if (type.Value.Namespace != "System.Reflection" || type.Value.Name != "AssemblyMetadataAttribute") { continue; }
                Check(attribute.Constructor.Kind == HandleKind.MemberReference && type.Value.PlatformReference,
                    "AssemblyMetadataAttribute must reference the framework contract, not an author-defined type.");
                var constructor = metadata.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
                Check(metadata.GetString(constructor.Name) == ".ctor" &&
                    metadata.GetBlobBytes(constructor.Signature).AsSpan().SequenceEqual(new byte[] { 0x20, 0x02, 0x01, 0x0e, 0x0e }),
                    "AssemblyMetadataAttribute must use the instance two-string constructor.");
                var value = metadata.GetBlobReader(attribute.Value);
                Check(value.ReadUInt16() == 1, "Invalid AssemblyMetadataAttribute prolog.");
                var key = value.ReadSerializedString();
                var content = value.ReadSerializedString();
                Check(value.ReadUInt16() == 0 && value.RemainingBytes == 0, "Invalid AssemblyMetadataAttribute arguments.");
                if (key != TypeGenerationManifestCarrier.MarkerKey) { continue; }
                Check(hash is null, "The reserved manifest marker must appear exactly once.");
                Check(content is not null, "The reserved manifest hash cannot be null.");
                TypeGenerationManifestChecks.Digest(content!, "/assembly/manifestHash");
                hash = content;
            }
            Check(hash is not null, "The implementation assembly has no reserved manifest marker.");
            cancellationToken.ThrowIfCancellationRequested();
            return new(identity.Name!, identity.FullName!, mvid, hash!);
        }
        catch (BadImageFormatException error)
        {
            throw new ContributionArtifactException("Invalid implementation assembly metadata.", error);
        }
    }

    private static (string Namespace, string Name, bool PlatformReference)? ConstructorType(MetadataReader metadata, EntityHandle constructor)
    {
        if (constructor.Kind == HandleKind.MethodDefinition)
        {
            var type = metadata.GetTypeDefinition(metadata.GetMethodDefinition((MethodDefinitionHandle)constructor).GetDeclaringType());
            return (metadata.GetString(type.Namespace), metadata.GetString(type.Name), false);
        }
        if (constructor.Kind != HandleKind.MemberReference) { return null; }
        var parent = metadata.GetMemberReference((MemberReferenceHandle)constructor).Parent;
        if (parent.Kind == HandleKind.TypeDefinition)
        {
            var type = metadata.GetTypeDefinition((TypeDefinitionHandle)parent);
            return (metadata.GetString(type.Namespace), metadata.GetString(type.Name), false);
        }
        if (parent.Kind != HandleKind.TypeReference) { return null; }
        var reference = metadata.GetTypeReference((TypeReferenceHandle)parent);
        var platform = false;
        if (reference.ResolutionScope.Kind == HandleKind.AssemblyReference)
        {
            var assembly = metadata.GetAssemblyReference((AssemblyReferenceHandle)reference.ResolutionScope);
            var name = metadata.GetString(assembly.Name);
            var identity = new AssemblyName { Name = name };
            var key = metadata.GetBlobBytes(assembly.PublicKeyOrToken);
            if ((assembly.Flags & AssemblyFlags.PublicKey) != 0) { identity.SetPublicKey(key); }
            else { identity.SetPublicKeyToken(key); }
            var token = TypeGenerationBytes.Hex(identity.GetPublicKeyToken() ?? []);
            platform = name is "System.Runtime" or "netstandard" or "mscorlib" or "System.Private.CoreLib" &&
                token is "b03f5f7f11d50a3a" or "b77a5c561934e089" or "7cec85d7bea7798e" or "cc7b13ffcd2ddd51";
        }
        return (metadata.GetString(reference.Namespace), metadata.GetString(reference.Name), platform);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) { throw new ContributionArtifactException(message); }
    }
}

internal static class ContributionArtifactVerifier
{
    public static VerifiedContributionArtifact Verify(TypeGenerationBuildContext expected, string carrierPath,
        string implementationPath, CancellationToken cancellationToken = default)
    {
        var result = Read(expected, carrierPath, implementationPath, ReleaseInformation.Version, cancellationToken);
        return new(result.Decoded.Header, carrierPath, implementationPath, result.Marker.ManifestContentHash, result.Marker.AssemblyMvid);
    }

    internal static (TypeGenerationDecodedContribution Decoded, AssemblyManifestMarker Marker) Read(
        TypeGenerationBuildContext expected, string carrierPath, string implementationPath, string expectedVersion,
        CancellationToken cancellationToken, ManifestArtifactDescriptor? selection = null, Func<string, Stream>? open = null)
    {
        expected.Validate(expectedVersion);
        open ??= File.OpenRead;
        using var carrierStream = open(carrierPath);
        var carrier = TypeGenerationManifestCarrier.Read(carrierStream, cancellationToken);
        var bytes = carrier.PayloadUtf8.AsMemory();
        TypeGenerationManifestCodec.ValidateContentHash(bytes.Span, carrier.DeclaredContentHash);
        if (selection is not null && selection.ManifestContentHash != carrier.DeclaredContentHash)
        {
            throw new ContributionArtifactException($"Carrier digest differs from the selected descriptor for '{expected.ProjectPath}'.");
        }
        using var assemblyStream = open(implementationPath);
        var marker = AssemblyManifestMarkerReader.Read(assemblyStream, cancellationToken);
        if (marker.ManifestContentHash != carrier.DeclaredContentHash)
        {
            throw new ContributionArtifactException($"Carrier/DLL digest mismatch. Carrier: '{carrierPath}'. Implementation: '{implementationPath}'. Rebuild the producer.");
        }
        if (selection is not null && (selection.AssemblyMvid != marker.AssemblyMvid ||
            !string.Equals(selection.AssemblyName, marker.AssemblyName, StringComparison.OrdinalIgnoreCase) ||
            !SameAssembly(selection.AssemblyIdentity, marker.AssemblyIdentity)))
        {
            throw new ContributionArtifactException($"Implementation MVID or assembly identity differs from the selected descriptor for '{expected.ProjectPath}'.");
        }
        var decoded = new TypeGenerationManifestCodec().DecodeForProduction(bytes, expectedVersion, cancellationToken);
        var actual = decoded.Header.Project;
        var context = new TypeGenerationBuildContext(decoded.Header.ProducerVersion, actual.ProjectPath, actual.TargetFramework,
            actual.Configuration, actual.Platform, actual.RuntimeIdentifier, actual.BuildVariantKey);
        var differences = new List<string>();
        if (!Production.ProductionPaths.Comparer.Equals(context.ProjectPath, expected.ProjectPath)) { differences.Add("projectPath"); }
        if (context.TargetFramework != expected.TargetFramework) { differences.Add("targetFramework"); }
        if (context.Configuration != expected.Configuration) { differences.Add("configuration"); }
        if (context.Platform != expected.Platform) { differences.Add("platform"); }
        if (context.RuntimeIdentifier != expected.RuntimeIdentifier) { differences.Add("runtimeIdentifier"); }
        if (context.BuildVariantKey != expected.BuildVariantKey) { differences.Add("buildVariantKey"); }
        if (context.ProducerVersion != expected.ProducerVersion) { differences.Add("producerVersion"); }
        if (!string.Equals(actual.AssemblyName, marker.AssemblyName, StringComparison.OrdinalIgnoreCase)) { differences.Add("assemblyName"); }
        if (!SameAssembly(actual.AssemblyIdentity, marker.AssemblyIdentity)) { differences.Add("assemblyIdentity"); }
        if (differences.Count > 0)
        {
            throw new ContributionArtifactException($"Producer or assembly identity mismatch ({string.Join(", ", differences)}) for '{expected.ProjectPath}' ({expected.TargetFramework}). Rebuild with the current Build Package and context.");
        }
        cancellationToken.ThrowIfCancellationRequested();
        return (decoded, marker);
    }

    internal static bool SameAssembly(string first, string second)
    {
        var left = new AssemblyName(first);
        var right = new AssemblyName(second);
        return string.Equals(left.Name, right.Name, StringComparison.OrdinalIgnoreCase) && left.Version == right.Version &&
            string.Equals(left.CultureName ?? "", right.CultureName ?? "", StringComparison.OrdinalIgnoreCase) &&
            left.ContentType == right.ContentType &&
            (left.Flags & AssemblyNameFlags.Retargetable) == (right.Flags & AssemblyNameFlags.Retargetable) &&
            (left.GetPublicKeyToken() ?? []).AsSpan().SequenceEqual(right.GetPublicKeyToken() ?? []);
    }
}
