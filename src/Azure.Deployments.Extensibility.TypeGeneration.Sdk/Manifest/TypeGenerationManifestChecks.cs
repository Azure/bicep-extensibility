// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace Azure.Deployments.Extensibility.TypeGeneration.Manifest;
internal static class TypeGenerationManifestChecks
{
    public static void Require([DoesNotReturnIf(false)] bool condition, string path, string reason)
    {
        if (!condition)
        {
            throw new TypeGenerationManifestException(path, reason);
        }
    }

    public static void Text(string? value, string path, bool nullable = false, bool nonempty = false)
    {
        if (value is null)
        {
            Require(nullable, path, "A string is required.");
            return;
        }

        Require(!nonempty || !string.IsNullOrWhiteSpace(value), path, "A nonblank string is required.");
        for (var index = 0; index < value.Length; index++)
        {
            if (char.IsHighSurrogate(value[index]))
            {
                Require(index + 1 < value.Length && char.IsLowSurrogate(value[index + 1]), path, "Unpaired UTF-16 surrogate.");
                index++;
            }
            else
            {
                Require(!char.IsLowSurrogate(value[index]), path, "Unpaired UTF-16 surrogate.");
            }
        }
    }

    public static void Array<T>(ImmutableArray<T> values, string path)
    {
        Require(!values.IsDefault, path, "An initialized array is required.");
        for (var index = 0; index < values.Length; index++)
        {
            Require(values[index] is not null, $"{path}/{index}", "Array entries cannot be null.");
        }
    }

    public static void Hex(string value, int length, string path) => Require(value.Length == length && value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f'), path, $"Expected {length} lowercase hexadecimal digits.");
    public static void Digest(string value, string path)
    {
        Text(value, path, nonempty: true);
        Require(value.StartsWith("sha256:", StringComparison.Ordinal), path, "Expected a sha256: digest.");
        Hex(value.Substring(7), 64, path);
    }

    public static void Producer(TypeGenerationProducerContext context)
    {
        Text(context.ProducerVersion, "/header/producerVersion", nonempty: true);
        Require(context.Project is not null, "/header/project", "Producer identity is required.");
        var project = context.Project!;
        Text(project.ProjectPath, "/header/project/projectPath", nonempty: true);
        // Generic decoding also accepts recorded absolute paths from another producer OS.
        var normalized = project.ProjectPath.Replace('\\', '/');
        var rooted = normalized.StartsWith("/", StringComparison.Ordinal) || normalized.Length >= 3 && (normalized[0] is >= 'a' and <= 'z' or >= 'A' and <= 'Z') && normalized[1] == ':' && normalized[2] == '/';
        var prefix = normalized.StartsWith("//", StringComparison.Ordinal) ? 2 : normalized.StartsWith("/", StringComparison.Ordinal) ? 1 : 3;
        var segments = rooted && normalized.Length >= prefix ? normalized.Substring(prefix).Split('/') : [];
        Require(rooted && segments.Length > 0 && segments.All(segment => segment.Length > 0 && segment is not ("." or "..")) && (prefix != 2 || segments.Length >= 3), "/header/project/projectPath", "Expected a normalized absolute producer path.");
        Text(project.AssemblyName, "/header/project/assemblyName", nonempty: true);
        Text(project.AssemblyIdentity, "/header/project/assemblyIdentity", nonempty: true);
        try
        {
            var identity = new AssemblyName(project.AssemblyIdentity);
            Require(identity.Version is not null && string.Equals(identity.Name, project.AssemblyName, StringComparison.OrdinalIgnoreCase), "/header/project/assemblyIdentity", "Expected a full CLR identity matching assemblyName.");
        }
        catch (Exception error)when (error is ArgumentException or FileLoadException)
        {
            throw new TypeGenerationManifestException("/header/project/assemblyIdentity", "Invalid CLR assembly display name.", error);
        }

        Text(project.TargetFramework, "/header/project/targetFramework", nonempty: true);
        Text(project.Configuration, "/header/project/configuration", nonempty: true);
        Text(project.Platform, "/header/project/platform", nonempty: true);
        Text(project.RuntimeIdentifier, "/header/project/runtimeIdentifier", nullable: true);
        Digest(project.BuildVariantKey, "/header/project/buildVariantKey");
    }

    public static Utf8JsonWriter Writer(Stream stream) => new(stream, new JsonWriterOptions { Indented = true, IndentCharacter = ' ', IndentSize = 2, NewLine = "\n", MaxDepth = 64, });
    public static void String(Utf8JsonWriter writer, string name, string? value, string path, bool nullable = false)
    {
        Text(value, path, nullable);
        writer.WriteString(name, value);
    }

    public static string Pointer(string parent, string name) => parent + "/" + name.Replace("~", "~0").Replace("/", "~1");
    public static void Utf8(ReadOnlySpan<byte> bytes)
    {
        try
        {
#if NETSTANDARD2_0
            _ = new UTF8Encoding(false, true).GetCharCount(bytes.ToArray());
#else
            _ = new UTF8Encoding(false, true).GetCharCount(bytes);
#endif
        }
        catch (DecoderFallbackException error)
        {
            throw new TypeGenerationManifestException("/", "Invalid UTF-8.", error);
        }
    }
}
