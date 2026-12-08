// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
using System.Collections.Immutable;
using System.Text.Json;
using Azure.Deployments.Extensibility.TypeGeneration.Diagnostics;
using Azure.Deployments.Extensibility.TypeGeneration.Roslyn.Validation;
using Azure.Deployments.Extensibility.TypeGeneration.Semantics;
using static Azure.Deployments.Extensibility.TypeGeneration.Manifest.TypeGenerationManifestChecks;

namespace Azure.Deployments.Extensibility.TypeGeneration.Manifest;
internal sealed class TypeGenerationManifestCodec(Action<TypeGenerationManifestStage>? checkpoint = null)
{
    public TypeGenerationEncodedManifest Encode(TypeGenerationProjectContribution contribution, TypeGenerationProducerContext context, CancellationToken cancellationToken = default)
    {
        if (contribution is null)
        {
            throw new ArgumentNullException(nameof(contribution));
        }

        if (context is null)
        {
            throw new ArgumentNullException(nameof(context));
        }

        Check(TypeGenerationManifestStage.Traverse, cancellationToken);
        Producer(context);
        var graph = new TypeGenerationManifestGraph(contribution, stage => Check(stage, cancellationToken));
        Check(TypeGenerationManifestStage.Validate, cancellationToken);
        TypeGenerationManifestValidator.Validate(contribution, graph.TypeIds, cancellationToken);
        Check(TypeGenerationManifestStage.Write, cancellationToken);
        var bytes = TypeGenerationManifestWriter.Write(contribution, context, graph, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return new(bytes.ToImmutableArray(), ContentHash(bytes));
    }

    public TypeGenerationDecodedContribution DecodePayload(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
    {
        Check(TypeGenerationManifestStage.Parse, cancellationToken);
        return TypeGenerationManifestReader.Decode(payload, stage => Check(stage, cancellationToken), cancellationToken);
    }

    public TypeGenerationEncodedManifest EncodeForProduction(TypeGenerationProjectContribution contribution, TypeGenerationProducerContext context, string expectedProducerVersion, CancellationToken cancellationToken = default)
    {
        if (contribution is null)
        {
            throw new ArgumentNullException(nameof(contribution));
        }

        if (context is null)
        {
            throw new ArgumentNullException(nameof(context));
        }

        var encoded = Encode(contribution, context, cancellationToken);
        ValidateProduction(new(1, context.ProducerVersion, context.Project), contribution, expectedProducerVersion, cancellationToken);
        return encoded;
    }

    public TypeGenerationDecodedContribution DecodeForProduction(ReadOnlyMemory<byte> payload, string expectedProducerVersion, CancellationToken cancellationToken = default)
    {
        var result = DecodePayload(payload, cancellationToken);
        ValidateProduction(result.Header, result.Contribution, expectedProducerVersion, cancellationToken);
        return result;
    }

    internal static void ValidateProduction(TypeGenerationManifestHeader header, TypeGenerationProjectContribution contribution, string expectedProducerVersion, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Text(expectedProducerVersion, "/expectedProducerVersion", nonempty: true);
        Require(header.ProtocolVersion == 1, "/header/protocolVersion", "Only protocol 1 is supported.");
        Require(header.ProducerVersion == expectedProducerVersion, "/header/producerVersion", $"Encountered '{header.ProducerVersion}', expected '{expectedProducerVersion}'. Align Build Package versions and rebuild.");
        Require(header.Project.TargetFramework is "net10.0" or "netstandard2.0", "/header/project/targetFramework", "Formal generation supports only net10.0 and netstandard2.0.");
        var diagnostics = PhaseOneModelValidator.ValidateResources(contribution.ResourceTypes, cancellationToken).ToBuilder();
        foreach (var candidate in contribution.ConfigurationCandidates)
        {
            if (candidate.Schema is { } schema)
            {
                diagnostics.AddRange(PhaseOneModelValidator.ValidateConfiguration(schema, candidate.SourceLocation, cancellationToken));
            }
        }

        var error = diagnostics.FirstOrDefault(diagnostic => diagnostic.Severity == TypeGenDiagnosticSeverity.Error);
        Require(error is null, "/typeNodes", $"Phase 1 production profile rejected the graph: {error?.Message}");
    }

    public static string ContentHash(ReadOnlySpan<byte> bytes) => "sha256:" + TypeGenerationBytes.Sha256(bytes);
    public static void ValidateContentHash(ReadOnlySpan<byte> bytes, string expected)
    {
        Digest(expected, "/contentHash");
        Require(ContentHash(bytes) == expected, "/contentHash", "The original payload bytes do not match the expected digest.");
    }

    public static string BuildVariantKey(IEnumerable<KeyValuePair<string, string>> properties, CancellationToken cancellationToken = default)
    {
        if (properties is null)
        {
            throw new ArgumentNullException(nameof(properties));
        }

        var normalized = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in properties)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Text(pair.Key, "/globalProperties/name", nonempty: true);
            Text(pair.Value, "/globalProperties/value");
            Require(normalized.TryAdd(pair.Key.ToUpperInvariant(), pair.Value), "/globalProperties/name", "Duplicate normalized property name.");
        }

        using var stream = new MemoryStream();
        using (var writer = Writer(stream))
        {
            writer.WriteStartArray();
            foreach (var pair in normalized)
            {
                cancellationToken.ThrowIfCancellationRequested();
                writer.WriteStartObject();
                writer.WriteString("name", pair.Key);
                writer.WriteString("value", pair.Value);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        cancellationToken.ThrowIfCancellationRequested();
        return ContentHash(stream.ToArray());
    }

    private void Check(TypeGenerationManifestStage stage, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        checkpoint?.Invoke(stage);
        cancellationToken.ThrowIfCancellationRequested();
    }
}
