// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Azure.Deployments.Extensibility.TypeGeneration.IO;

namespace Azure.Deployments.Extensibility.TypeGeneration.Tool;

internal static class TypeGenerationOutputPath
{
    public static string Resolve(string outputPath)
    {
        try { return TypeGenerationPaths.Resolve(outputPath); }
        catch (TypeGenerationPathException error) { throw Adapt(error); }
    }

    public static void RejectInputCollision(string outputPath, string projectPath, IEnumerable<string>? sourcePaths = null)
    {
        try { TypeGenerationPaths.RejectInputCollision(outputPath, projectPath, sourcePaths); }
        catch (TypeGenerationPathException error) { throw Adapt(error); }
    }

    public static void ValidateLeaf(string path)
    {
        try { TypeGenerationPaths.ValidateLeaf(path); }
        catch (TypeGenerationPathException error) { throw Adapt(error); }
    }

    internal static ToolException Adapt(TypeGenerationPathException error) => error.Failure switch
    {
        TypeGenerationPathFailure.InvalidInput => new("TGH1002", error.Message, error.InnerException),
        TypeGenerationPathFailure.InvalidOutput => new("TGH1011", error.Message, error.InnerException, exitCode: 2),
        TypeGenerationPathFailure.Access => new("TGH1012", error.Message, error.InnerException),
        _ => throw new ArgumentOutOfRangeException(nameof(error)),
    };
}
