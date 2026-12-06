// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Immutable;
using Azure.Deployments.Extensibility.TypeGeneration.IO;

namespace Azure.Deployments.Extensibility.TypeGeneration.Tool;

internal sealed record PackagePublishResult(string OutputPath, bool Changed);

internal sealed class TypeGenerationPackagePublisher
{
    private readonly AtomicFilePublisher publisher;
    public TypeGenerationPackagePublisher() => publisher = new();
    internal TypeGenerationPackagePublisher(Func<string, FileStream> createStagingFile, Action<string, string> commitFile, Action<string> deleteStagingFile)
        => publisher = new(createStagingFile, commitFile, deleteStagingFile);

    public async Task<PackagePublishResult> PublishAsync(string outputPath, ImmutableArray<byte> archiveBytes, CancellationToken cancellationToken = default)
    {
        try
        {
            var result = await publisher.PublishAsync(outputPath, archiveBytes, cancellationToken);
            return new(result.OutputPath, result.Changed);
        }
        catch (TypeGenerationPathException error) { throw TypeGenerationOutputPath.Adapt(error); }
        catch (AtomicFilePublicationException error)
        {
            throw new ToolException(error.CleanupFailure ? "TGH1013" : "TGH1012", error.Message, error.InnerException);
        }
    }
}
