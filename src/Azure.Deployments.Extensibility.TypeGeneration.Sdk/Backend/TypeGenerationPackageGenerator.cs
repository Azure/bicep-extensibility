// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Azure.Deployments.Extensibility.TypeGeneration.Backend.Packaging;
using Azure.Deployments.Extensibility.TypeGeneration.Backend.Validation;
using Azure.Deployments.Extensibility.TypeGeneration.Semantics;
using Azure.Deployments.Extensibility.TypeGeneration.Diagnostics;

namespace Azure.Deployments.Extensibility.TypeGeneration.Backend;

public sealed class TypeGenerationPackageGenerator
{
    public TypeGenerationPackageResult Generate(
        ExtensionTypeSemanticModel model,
        CancellationToken cancellationToken = default)
        => GenerateWithContext(model, cancellationToken, null);

    internal TypeGenerationPackageResult GenerateWithContext(ExtensionTypeSemanticModel model, CancellationToken cancellationToken,
        Action<TypeGenDiagnostic, TypeGenerationBackendDiagnosticContext>? capture)
    {
        var json = TypeGenerationJsonGenerator.GenerateWithContext(model, cancellationToken, capture);
        if (!json.Succeeded)
        {
            return new(null, json.Diagnostics);
        }

        var archive = TypeGenerationArchiveWriter.Write(json.Model!, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return new(archive.Package, TypeGenerationModelValidator.OrderDiagnostics(json.Diagnostics.AddRange(archive.Diagnostics)));
    }
}
