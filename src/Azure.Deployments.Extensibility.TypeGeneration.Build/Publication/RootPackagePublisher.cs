// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Immutable;
using Azure.Deployments.Extensibility.TypeGeneration.Backend;
using Azure.Deployments.Extensibility.TypeGeneration.Backend.Packaging;
using Azure.Deployments.Extensibility.TypeGeneration.Backend.Serialization;
using Azure.Deployments.Extensibility.TypeGeneration.Backend.Validation;
using Azure.Deployments.Extensibility.TypeGeneration.IO;

namespace Bicep.TypeGeneration.MSBuild.Publication;

internal enum PackagePublicationStage { BeforeReceiptStage, ReceiptStaged, BeforeArchiveCommit, ArchiveCommitted, BeforeReceiptCommit, ReceiptCommitted }
internal sealed record RootPackagePublication(string Path, bool Changed);
internal sealed class PackagePublicationException(string message, bool archiveCommitted, Exception inner) : IOException(message, inner)
{
    public bool ArchiveCommitted { get; } = archiveCommitted;
}

internal sealed class RootPackagePublisher(Action<PackagePublicationStage>? checkpoint = null)
{
    public async Task<RootPackagePublication> PublishAsync(PackageOutputRequest request, TypeGenerationPackage package,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        request.Validate();
        var files = new TypeGenerationSerializedPackage(package.IndexJson, package.TypesJson);
        var validated = TypeGenerationPackageValidator.Validate(files, cancellationToken: cancellationToken);
        Require(validated.Succeeded, string.Join("; ", validated.Diagnostics.Select(value => value.Message)));
        var archiveValidation = TypeGenerationArchiveValidator.Validate(package.ArchiveBytes, validated.Model!, cancellationToken);
        Require(archiveValidation.Succeeded, string.Join("; ", archiveValidation.Diagnostics.Select(value => value.Message)));
        var existing = PackageOwnershipPaths.Exists(request.Destination);
        byte[]? oldBytes = existing
            ? request.IsDefault ? File.ReadAllBytes(request.Destination) : PackageOwnership.ReadOwned(request, cancellationToken)
            : null;
        if (oldBytes is not null)
        {
            try
            {
                var previous = TypeGenerationArchiveReader.Read(oldBytes.ToImmutableArray(), cancellationToken);
                if (previous.IndexJson.AsSpan().SequenceEqual(files.IndexJson.AsSpan()) && previous.TypesJson.AsSpan().SequenceEqual(files.TypesJson.AsSpan()))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return new(request.Destination, false);
                }
            }
            catch (InvalidDataException error)
            {
                if (!request.IsDefault)
                {
                    throw new PackageOwnershipException("The non-default archive is invalid. Explicit author recovery is required: " + error.Message, error);
                }
            }
        }

        string? receiptTemporary = null;
        var archiveCommitted = false;
        Exception? primary = null;
        try
        {
            var publisher = new AtomicFilePublisher(
                path => new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous),
                (source, destination) =>
                {
                    checkpoint?.Invoke(PackagePublicationStage.BeforeArchiveCommit);
                    cancellationToken.ThrowIfCancellationRequested();
                    File.Move(source, destination, overwrite: true);
                    archiveCommitted = true;
                }, File.Delete);
            var result = await publisher.PublishAsync(request.Destination, package.ArchiveBytes, cancellationToken, temporary =>
            {
                var candidate = File.ReadAllBytes(temporary).ToImmutableArray();
                var check = TypeGenerationArchiveValidator.Validate(candidate, validated.Model!, cancellationToken);
                Require(check.Succeeded, string.Join("; ", check.Diagnostics.Select(value => value.Message)));
                if (!request.IsDefault)
                {
                    checkpoint?.Invoke(PackagePublicationStage.BeforeReceiptStage);
                    cancellationToken.ThrowIfCancellationRequested();
                    Directory.CreateDirectory(request.Owner.StateDirectory);
                    var path = Path.Combine(request.Owner.StateDirectory, "package-ownership." + Guid.NewGuid().ToString("N") + ".tmp");
                    using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        receiptTemporary = path;
                        var receipt = new PackageOwnershipReceipt(request.Owner, request.Destination, PackageOwnership.Digest(candidate.AsSpan())).Encode();
                        output.Write(receipt);
                        output.Flush(flushToDisk: true);
                    }
                    checkpoint?.Invoke(PackagePublicationStage.ReceiptStaged);
                }
                request.Validate();
                if (!request.IsDefault)
                {
                    if (existing) { _ = PackageOwnership.ReadOwned(request, cancellationToken); }
                    else { PackageOwnershipPaths.Require(!PackageOwnershipPaths.Exists(request.Destination), "A non-default destination appeared before publication; ownership is unproven."); }
                }
                cancellationToken.ThrowIfCancellationRequested();
            });
            Require(result.Changed, "Publication unexpectedly bypassed the staged commit.");
            checkpoint?.Invoke(PackagePublicationStage.ArchiveCommitted);
            if (!request.IsDefault)
            {
                cancellationToken.ThrowIfCancellationRequested();
                checkpoint?.Invoke(PackagePublicationStage.BeforeReceiptCommit);
                cancellationToken.ThrowIfCancellationRequested();
                PackageOwnershipPaths.File(request.Owner.ReceiptPath);
                File.Move(receiptTemporary!, request.Owner.ReceiptPath, overwrite: true);
                receiptTemporary = null;
                checkpoint?.Invoke(PackagePublicationStage.ReceiptCommitted);
            }
            return new(result.OutputPath, true);
        }
        catch (OperationCanceledException error) { primary = error; throw; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or TypeGenerationPathException)
        {
            primary = error;
            throw new PackagePublicationException(
                $"Package publication failed for '{request.Destination}'. Archive committed: {archiveCommitted}. {error.Message}", archiveCommitted, error);
        }
        finally
        {
            if (receiptTemporary is not null)
            {
                try { File.Delete(receiptTemporary); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    throw new PackagePublicationException($"Cannot clean owned receipt staging file '{receiptTemporary}'. Original failure: {primary?.Message}", archiveCommitted, error);
                }
            }
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) { throw new InvalidDataException(message); }
    }
}
