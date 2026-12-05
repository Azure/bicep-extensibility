// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
using System.Text.Json;
using static Azure.Deployments.Extensibility.TypeGeneration.Manifest.TypeGenerationManifestChecks;

namespace Azure.Deployments.Extensibility.TypeGeneration.Manifest;
internal sealed record TypeGenerationBuildContext(string ProducerVersion, string ProjectPath, string TargetFramework, string Configuration, string Platform, string? RuntimeIdentifier, string BuildVariantKey)
{
    public TypeGenerationProducerContext WithAssembly(string name, string identity) => new(ProducerVersion, new(ProjectPath, name, identity, TargetFramework, Configuration, Platform, RuntimeIdentifier, BuildVariantKey));
    public byte[] Encode()
    {
        Validate(ProducerVersion);
        using var stream = new MemoryStream();
        using (var writer = Writer(stream))
        {
            Write(writer);
        }

        return stream.ToArray();
    }

    internal void Write(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteNumber("contextVersion", 1);
        writer.WriteNumber("protocolVersion", 1);
        writer.WriteString("producerVersion", ProducerVersion);
        writer.WriteString("projectPath", ProjectPath);
        writer.WriteString("targetFramework", TargetFramework);
        writer.WriteString("configuration", Configuration);
        writer.WriteString("platform", Platform);
        writer.WriteString("runtimeIdentifier", RuntimeIdentifier);
        writer.WriteString("buildVariantKey", BuildVariantKey);
        writer.WriteEndObject();
    }

    public static TypeGenerationBuildContext Decode(string token, string expectedVersion, CancellationToken cancellationToken)
    {
        var bytes = TypeGenerationTransportEncoding.DecodeBase64(token, "/producerContext");
        using var document = TypeGenerationManifestReader.ParseDocument(bytes, cancellationToken);
        var fields = new TypeGenerationManifestReader.Fields(document.RootElement, "");
        fields.Expect("contextVersion", "protocolVersion", "producerVersion", "projectPath", "targetFramework", "configuration", "platform", "runtimeIdentifier", "buildVariantKey");
        Require(fields.Int("contextVersion") == 1, "/contextVersion", "Only context version 1 is supported.");
        Require(fields.Int("protocolVersion") == 1, "/protocolVersion", "Only protocol version 1 is supported.");
        var result = new TypeGenerationBuildContext(fields.String("producerVersion"), fields.String("projectPath"), fields.String("targetFramework"), fields.String("configuration"), fields.String("platform"), fields.NullableString("runtimeIdentifier"), fields.String("buildVariantKey"));
        result.Validate(expectedVersion);
        return result;
    }

    public void Validate(string expectedVersion)
    {
        Require(ProducerVersion == expectedVersion, "/producerVersion", $"Expected Build Package version '{expectedVersion}', encountered '{ProducerVersion}'.");
        Require(TargetFramework is "net10.0" or "netstandard2.0", "/targetFramework", "Use net10.0 or netstandard2.0.");
        Require(RuntimeIdentifier != "", "/runtimeIdentifier", "An unset runtime identifier must be null.");
        Producer(WithAssembly("Context", "Context, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null"));
    }
}

internal static class TypeGenerationTransportEncoding
{
    public static byte[] DecodeBase64(string value, string path)
    {
        Text(value, path, nonempty: true);
        Require(value.Length % 4 == 0 && value.All(character => character is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '+' or '/' or '='), path, "Expected padded standard Base64 without whitespace.");
        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(value);
        }
        catch (FormatException error)
        {
            throw new TypeGenerationManifestException(path, "Invalid Base64 padding.", error);
        }

        Require(Convert.ToBase64String(bytes) == value, path, "Non-canonical Base64 encoding.");
        return bytes;
    }
}
