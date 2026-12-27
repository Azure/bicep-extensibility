// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
using Azure.Deployments.Extensibility.TypeGeneration.Semantics;
using Microsoft.CodeAnalysis;

namespace Azure.Deployments.Extensibility.TypeGeneration.Roslyn;
internal static class SourceLocationConverter
{
    public static SourceLocation? FromSymbol(ISymbol symbol, TypeGenerationSourceCapture? sources = null) => symbol.Locations.Where(location => location.IsInSource).OrderBy(location => location.SourceTree?.FilePath, StringComparer.Ordinal).ThenBy(location => location.SourceSpan.Start).Select(location => FromLocation(location, sources)).FirstOrDefault();
    public static SourceLocation? FromLocation(Location location, TypeGenerationSourceCapture? sources = null)
    {
        if (location is null)
        {
            throw new ArgumentNullException(nameof(location));
        }

        if (sources is not null)
        {
            return sources.Capture(location);
        }

        if (!location.IsInSource || location.SourceTree is not { } tree)
        {
            return null;
        }

        return new SourceLocation
        {
            FilePath = tree.FilePath,
            Start = location.SourceSpan.Start,
            Length = location.SourceSpan.Length,
        };
    }
}
