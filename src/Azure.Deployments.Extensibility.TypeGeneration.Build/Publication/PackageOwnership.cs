// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Immutable;
using System.Security.Cryptography;
using Azure.Deployments.Extensibility.TypeGeneration.Diagnostics;
using Azure.Deployments.Extensibility.TypeGeneration.IO;
using Azure.Deployments.Extensibility.TypeGeneration.Manifest;
using Bicep.TypeGeneration.MSBuild.Production;

namespace Bicep.TypeGeneration.MSBuild.Publication;

internal sealed class PackageOwnershipException(string message, Exception? inner = null) : IOException(message, inner);
internal sealed record PackageOutputSlot(string ProjectPath, string TargetFramework, string IntermediateDirectory)
{
    public string StateDirectory => Path.Combine(IntermediateDirectory, "bicep-type-generation");
    public string DefaultPackagePath => Path.Combine(StateDirectory, "types.tgz");
    public string ReceiptPath => Path.Combine(StateDirectory, "package-ownership.json");

    public void Validate()
    {
        PackageOwnershipPaths.File(ProjectPath);
        PackageOwnershipPaths.Directory(IntermediateDirectory);
        PackageOwnershipPaths.Require(TargetFramework is "net10.0" or "netstandard2.0", "The output slot must use a supported producer framework.");
    }
}

internal sealed record PackageOutputRequest(PackageOutputSlot Owner, string Destination,
    ImmutableArray<string> ProtectedPaths, ImmutableArray<string> DeclaredFrameworks, string? FrameworkSelector = null)
{
    public bool IsDefault => ProductionPaths.Comparer.Equals(Destination, Owner.DefaultPackagePath);

    public void Validate()
    {
        Owner.Validate();
        PackageOwnershipPaths.Require(!DeclaredFrameworks.IsDefaultOrEmpty &&
            DeclaredFrameworks.Contains(Owner.TargetFramework, StringComparer.Ordinal), "The current framework is missing from the declared output context.");
        PackageOwnershipPaths.Require(string.IsNullOrEmpty(FrameworkSelector) ||
            FrameworkSelector == Owner.TargetFramework && DeclaredFrameworks.Contains(FrameworkSelector, StringComparer.Ordinal),
            "The output request is not the selected root framework.");
        PackageOwnershipPaths.Require(DeclaredFrameworks.Length <= 1 || !string.IsNullOrEmpty(FrameworkSelector) ||
            ProductionPaths.Within(Destination, Owner.IntermediateDirectory), "A multi-target root without a selector must publish inside its current intermediate directory.");
        ValidateProtectedPaths(Owner, Destination, ProtectedPaths);
    }

    internal static void ValidateProtectedPaths(PackageOutputSlot owner, string destination, ImmutableArray<string> protectedPaths)
    {
        PackageOwnershipPaths.Require(!protectedPaths.IsDefault, "Protected output/input paths must be initialized.");
        PackageOwnershipPaths.File(destination);
        PackageOwnershipPaths.File(owner.DefaultPackagePath);
        PackageOwnershipPaths.File(owner.ReceiptPath);
        PackageOwnershipPaths.Require(!ProductionPaths.Comparer.Equals(destination, owner.ReceiptPath), "A package cannot overwrite its ownership receipt.");
        var reserved = protectedPaths.Append(owner.ProjectPath).ToArray();
        foreach (var path in reserved)
        {
            PackageOwnershipPaths.File(path);
            PackageOwnershipPaths.Require(!ProductionPaths.Comparer.Equals(destination, path) &&
                !ProductionPaths.Comparer.Equals(owner.DefaultPackagePath, path) && !ProductionPaths.Comparer.Equals(owner.ReceiptPath, path),
                $"Package or receipt output overlaps protected path '{path}'.");
        }
    }
}

internal static class PackageOwnershipPaths
{
    public static void File(string path)
    {
        Normalized(path, directory: false);
        RejectAliases(path);
        _ = TypeGenerationPaths.Resolve(path);
    }

    public static void Directory(string path)
    {
        Normalized(path, directory: true);
        RejectAliases(path);
        _ = TypeGenerationPaths.ResolveDirectory(path);
    }

    private static void Normalized(string path, bool directory)
    {
        Require(!string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path), $"Output ownership path '{path}' must be absolute.");
        var full = Path.GetFullPath(path);
        if (directory) { full = Path.TrimEndingDirectorySeparator(full); }
        var original = path.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        Require(ProductionPaths.Comparer.Equals(original, full), $"Output ownership path '{path}' must be normalized.");
    }

    private static void RejectAliases(string path)
    {
        var root = Path.GetPathRoot(path)!;
        var current = root;
        foreach (var part in path[root.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            if (Attributes(current) is { } attributes)
            {
                Require((attributes & FileAttributes.ReparsePoint) == 0, $"Aliased output/input path '{current}' cannot establish package isolation.");
            }
        }
    }

    public static FileAttributes? Attributes(string path)
    {
        try { return System.IO.File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    public static bool Exists(string path) => Attributes(path) is not null;
    public static void Require(bool condition, string message)
    {
        if (!condition) { throw new PackageOwnershipException(message); }
    }
}

internal sealed record PackageOwnershipReceipt(PackageOutputSlot Owner, string PackagePath, string ArchiveSha256)
{
    public byte[] Encode()
    {
        Validate();
        using var stream = new MemoryStream();
        using (var writer = TypeGenerationManifestChecks.Writer(stream))
        {
            writer.WriteStartObject();
            writer.WriteNumber("version", 1);
            writer.WriteString("projectPath", Owner.ProjectPath);
            writer.WriteString("targetFramework", Owner.TargetFramework);
            writer.WriteString("intermediateDirectory", Owner.IntermediateDirectory);
            writer.WriteString("packagePath", PackagePath);
            writer.WriteString("archiveSha256", ArchiveSha256);
            writer.WriteEndObject();
        }
        return stream.ToArray();
    }

    public static PackageOwnershipReceipt Decode(byte[] bytes, CancellationToken cancellationToken = default)
    {
        try
        {
            using var document = TypeGenerationManifestReader.ParseDocument(bytes, cancellationToken);
            var fields = new TypeGenerationManifestReader.Fields(document.RootElement, "");
            fields.Expect("version", "projectPath", "targetFramework", "intermediateDirectory", "packagePath", "archiveSha256");
            PackageOwnershipPaths.Require(fields.Int("version") == 1, "Only ownership receipt version 1 is supported.");
            var receipt = new PackageOwnershipReceipt(new(fields.String("projectPath"), fields.String("targetFramework"), fields.String("intermediateDirectory")),
                fields.String("packagePath"), fields.String("archiveSha256"));
            receipt.Validate();
            return receipt;
        }
        catch (TypeGenerationManifestException error)
        {
            throw new PackageOwnershipException("Invalid package ownership receipt: " + error.Message, error);
        }
    }

    public bool MatchesOwner(PackageOutputSlot owner) =>
        ProductionPaths.Comparer.Equals(Owner.ProjectPath, owner.ProjectPath) && Owner.TargetFramework == owner.TargetFramework &&
        ProductionPaths.Comparer.Equals(Owner.IntermediateDirectory, owner.IntermediateDirectory);

    public bool Matches(PackageOutputSlot owner, string path) => MatchesOwner(owner) && ProductionPaths.Comparer.Equals(PackagePath, path);

    private void Validate()
    {
        Owner.Validate();
        PackageOwnershipPaths.File(PackagePath);
        PackageOwnershipPaths.Require(!ProductionPaths.Comparer.Equals(PackagePath, Owner.DefaultPackagePath), "The fixed default package must not have a non-default ownership receipt.");
        TypeGenerationManifestChecks.Hex(ArchiveSha256, 64, "/archiveSha256");
    }
}

internal static class PackageOwnership
{
    public static string Digest(ReadOnlySpan<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    public static byte[] ReadOwned(PackageOutputRequest request, CancellationToken cancellationToken)
    {
        request.Validate();
        PackageOwnershipPaths.Require(!request.IsDefault, "A non-default ownership proof was required.");
        PackageOwnershipPaths.Require(PackageOwnershipPaths.Exists(request.Owner.ReceiptPath),
            $"Cannot establish ownership of '{request.Destination}': the receipt is missing. Choose another destination or explicitly remove the file after checking ownership.");
        var receipt = PackageOwnershipReceipt.Decode(System.IO.File.ReadAllBytes(request.Owner.ReceiptPath), cancellationToken);
        PackageOwnershipPaths.Require(receipt.Matches(request.Owner, request.Destination), $"Ownership receipt does not match the current owner and destination '{request.Destination}'.");
        var archive = System.IO.File.ReadAllBytes(request.Destination);
        cancellationToken.ThrowIfCancellationRequested();
        PackageOwnershipPaths.Require(Digest(archive) == receipt.ArchiveSha256, $"Archive bytes at '{request.Destination}' differ from their ownership receipt. Explicit author recovery is required.");
        return archive;
    }

    public static ImmutableArray<TypeGenDiagnostic> Clean(PackageOutputSlot owner, string? selectedDestination,
        ImmutableArray<string> protectedPaths, CancellationToken cancellationToken = default)
    {
        owner.Validate();
        var destination = selectedDestination ?? owner.DefaultPackagePath;
        PackageOutputRequest.ValidateProtectedPaths(owner, destination, protectedPaths);
        var diagnostics = ImmutableArray.CreateBuilder<TypeGenDiagnostic>();
        var nonDefault = selectedDestination is not null && !ProductionPaths.Comparer.Equals(destination, owner.DefaultPackagePath);
        var removeReceipt = false;
        var removePackage = nonDefault && PackageOwnershipPaths.Exists(destination);
        if (removePackage)
        {
            _ = ReadOwned(new(owner, destination, protectedPaths, [owner.TargetFramework]), cancellationToken);
            removeReceipt = true;
        }
        else if (nonDefault && PackageOwnershipPaths.Exists(owner.ReceiptPath))
        {
            try
            {
                removeReceipt = PackageOwnershipReceipt.Decode(System.IO.File.ReadAllBytes(owner.ReceiptPath), cancellationToken).Matches(owner, destination);
            }
            catch (Exception error) when (error is PackageOwnershipException or ArgumentException or TypeGenerationPathException)
            {
                diagnostics.Add(new(TypeGenDiagnosticCodes.PackageOwnership, TypeGenDiagnosticSeverity.Warning,
                    $"The current package is absent; the unverified receipt was preserved. {error.Message}", null));
            }
        }
        var staging = new List<string>();
        if (System.IO.Directory.Exists(owner.StateDirectory))
        {
            foreach (var path in System.IO.Directory.EnumerateFiles(owner.StateDirectory, "package-ownership.*.tmp"))
            {
                var name = Path.GetFileName(path);
                var suffix = name["package-ownership.".Length..^4];
                if (!Guid.TryParseExact(suffix, "N", out _)) { continue; }
                try
                {
                    PackageOwnershipPaths.File(path);
                    var receipt = PackageOwnershipReceipt.Decode(System.IO.File.ReadAllBytes(path), cancellationToken);
                    if (receipt.MatchesOwner(owner)) { staging.Add(path); }
                }
                catch (Exception error) when (error is PackageOwnershipException or ArgumentException or TypeGenerationPathException)
                {
                    diagnostics.Add(new(TypeGenDiagnosticCodes.PackageOwnership, TypeGenDiagnosticSeverity.Warning,
                        $"Unverified local receipt staging file '{path}' was preserved. {error.Message}", null));
                }
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        CompilationState.DeleteIfPresent(owner.DefaultPackagePath);
        if (removePackage) { System.IO.File.Delete(destination); }
        if (removeReceipt) { System.IO.File.Delete(owner.ReceiptPath); }
        foreach (var path in staging) { System.IO.File.Delete(path); }
        return diagnostics.ToImmutable();
    }
}
