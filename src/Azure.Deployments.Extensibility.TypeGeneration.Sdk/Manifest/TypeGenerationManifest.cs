// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Immutable;
using Azure.Deployments.Extensibility.TypeGeneration.Diagnostics;
using Azure.Deployments.Extensibility.TypeGeneration.Semantics;

namespace Azure.Deployments.Extensibility.TypeGeneration.Manifest;

internal sealed record TypeGenerationProducerIdentity(
    string ProjectPath,
    string AssemblyName,
    string AssemblyIdentity,
    string TargetFramework,
    string Configuration,
    string Platform,
    string? RuntimeIdentifier,
    string BuildVariantKey);

internal sealed record TypeGenerationProducerContext(string ProducerVersion, TypeGenerationProducerIdentity Project);

internal sealed record TypeGenerationManifestHeader(int ProtocolVersion, string ProducerVersion, TypeGenerationProducerIdentity Project);

internal sealed record TypeGenerationEncodedManifest(ImmutableArray<byte> Utf8Json, string ContentHash);

internal sealed record TypeGenerationDecodedContribution(TypeGenerationManifestHeader Header, TypeGenerationProjectContribution Contribution);

internal sealed class TypeGenerationManifestException(string fieldPath, string reason, Exception? inner = null)
    : Exception($"Manifest field '{fieldPath}': {reason}", inner)
{
    public string FieldPath { get; } = fieldPath;

    public TypeGenDiagnostic Diagnostic => new(TypeGenDiagnosticCodes.InvalidManifest, TypeGenDiagnosticSeverity.Error, Message, null);
}

internal enum TypeGenerationManifestStage
{
    Traverse,
    Write,
    Parse,
    Allocate,
    Link,
    Validate,
}
