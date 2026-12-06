// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Immutable;
using Azure.Deployments.Extensibility.TypeGeneration.Diagnostics;
using Azure.Deployments.Extensibility.TypeGeneration.Semantics;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

namespace Bicep.TypeGeneration.MSBuild.Aggregation;

internal sealed record RootDiagnosticEvent(string Code, TypeGenDiagnosticSeverity Severity, string Message,
    string File, int StartLine, int StartColumn, int EndLine, int EndColumn);

internal static class RootDiagnosticReporter
{
    public static ImmutableArray<RootDiagnosticEvent> Render(TypeGenerationAggregateDiagnostic diagnostic)
    {
        var output = ImmutableArray.CreateBuilder<RootDiagnosticEvent>();
        var primary = Position(diagnostic.Primary);
        var related = diagnostic.Related.Select(value => (Origin: value, Position: Position(value))).ToArray();
        var details = string.Join("; ", new[] { Describe(diagnostic.Primary) }.Concat(diagnostic.Related.Select(Describe)));
        output.Add(Event(primary, diagnostic.Diagnostic.Message + " [" + details + "]"));
        foreach (var location in related)
        {
            if (location.Position.StartLine > 0 && Path.IsPathFullyQualified(location.Position.File))
            {
                output.Add(Event(location.Position,
                    $"Related declaration for {diagnostic.Diagnostic.Code}: {diagnostic.Diagnostic.Message} Primary: {Describe(diagnostic.Primary)}. Related: {Describe(location.Origin)}."));
            }
        }
        return output.ToImmutable();

        RootDiagnosticEvent Event(PositionValue position, string message) => new(diagnostic.Diagnostic.Code, diagnostic.Diagnostic.Severity,
            message, position.File, position.StartLine, position.StartColumn, position.EndLine, position.EndColumn);
    }

    public static void Report(TaskLoggingHelper log, IEnumerable<TypeGenerationAggregateDiagnostic> diagnostics, Func<string, bool>? warningsAsErrors = null)
    {
        foreach (var diagnostic in diagnostics.SelectMany(value => Render(value)))
        {
            var severity = diagnostic.Severity == TypeGenDiagnosticSeverity.Warning && warningsAsErrors?.Invoke(diagnostic.Code) == true
                ? TypeGenDiagnosticSeverity.Error : diagnostic.Severity;
            switch (severity)
            {
                case TypeGenDiagnosticSeverity.Error:
                    log.LogError(null, diagnostic.Code, null, diagnostic.File, diagnostic.StartLine, diagnostic.StartColumn,
                        diagnostic.EndLine, diagnostic.EndColumn, diagnostic.Message);
                    break;
                case TypeGenDiagnosticSeverity.Warning:
                    log.LogWarning(null, diagnostic.Code, null, diagnostic.File, diagnostic.StartLine, diagnostic.StartColumn,
                        diagnostic.EndLine, diagnostic.EndColumn, diagnostic.Message);
                    break;
                case TypeGenDiagnosticSeverity.Info:
                    log.LogMessage(MessageImportance.Normal, "{0}: {1}", diagnostic.Code, diagnostic.Message);
                    break;
                case TypeGenDiagnosticSeverity.Hidden:
                    log.LogMessage(MessageImportance.Low, "{0}: {1}", diagnostic.Code, diagnostic.Message);
                    break;
                default: throw new ArgumentOutOfRangeException(nameof(diagnostics));
            }
        }
    }

    private static string Describe(TypeGenerationDiagnosticOrigin location)
    {
        var text = location.Origin.Display + (location.Subject is null ? "" : ": " + location.Subject);
        if (location.Location is { } source)
        {
            if (location.Origin.Sources.Locations.TryGetValue(source, out var entry))
            {
                var range = entry.Mapped ?? entry.Physical;
                return $"{text}, {range.Path}({range.StartLine},{range.StartColumn})";
            }
            return $"{text}, {source.FilePath} (UTF-16 offset {source.Start}, length {source.Length}; no captured line range)";
        }
        return text;
    }

    private static PositionValue Position(TypeGenerationDiagnosticOrigin location)
    {
        if (location.Location is { } source && location.Origin.Sources.Locations.TryGetValue(source, out var entry))
        {
            var range = entry.Mapped ?? entry.Physical;
            if (Path.IsPathFullyQualified(range.Path))
            {
                return new(range.Path, range.StartLine, range.StartColumn, range.EndLine, range.EndColumn);
            }
        }
        return new(Path.IsPathFullyQualified(location.Origin.Project) ? location.Origin.Project : "", 0, 0, 0, 0);
    }

    private sealed record PositionValue(string File, int StartLine, int StartColumn, int EndLine, int EndColumn);
}
