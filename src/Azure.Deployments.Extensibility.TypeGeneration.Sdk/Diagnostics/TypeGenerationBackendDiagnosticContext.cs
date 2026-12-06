// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Immutable;

namespace Azure.Deployments.Extensibility.TypeGeneration.Diagnostics;

internal sealed record TypeGenerationBackendDiagnosticContext(
    string? ResourceName, ImmutableArray<string> Versions, bool Configuration, string Path);
