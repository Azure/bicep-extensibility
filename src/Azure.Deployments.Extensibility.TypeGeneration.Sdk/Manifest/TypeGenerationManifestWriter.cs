// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
using System.Collections.Immutable;
using System.Text.Json;
using Azure.Deployments.Extensibility.TypeGeneration.Diagnostics;
using Azure.Deployments.Extensibility.TypeGeneration.Semantics;
using static Azure.Deployments.Extensibility.TypeGeneration.Manifest.TypeGenerationManifestChecks;

namespace Azure.Deployments.Extensibility.TypeGeneration.Manifest;
internal sealed class TypeGenerationManifestWriter(Utf8JsonWriter writer, TypeGenerationProjectContribution contribution, TypeGenerationManifestGraph graph, CancellationToken cancellationToken)
{
    public static byte[] Write(TypeGenerationProjectContribution contribution, TypeGenerationProducerContext context, TypeGenerationManifestGraph graph, CancellationToken cancellationToken)
    {
        using var stream = new MemoryStream();
        using (var json = Writer(stream))
        {
            new TypeGenerationManifestWriter(json, contribution, graph, cancellationToken).Payload(context);
        }

        return stream.ToArray();
    }

    private void Payload(TypeGenerationProducerContext context)
    {
        writer.WriteStartObject();
        writer.WriteStartObject("header");
        writer.WriteNumber("protocolVersion", 1);
        String(writer, "producerVersion", context.ProducerVersion, "/header/producerVersion");
        writer.WriteStartObject("project");
        var project = context.Project;
        String(writer, "projectPath", project.ProjectPath, "/header/project/projectPath");
        String(writer, "assemblyName", project.AssemblyName, "/header/project/assemblyName");
        String(writer, "assemblyIdentity", project.AssemblyIdentity, "/header/project/assemblyIdentity");
        String(writer, "targetFramework", project.TargetFramework, "/header/project/targetFramework");
        String(writer, "configuration", project.Configuration, "/header/project/configuration");
        String(writer, "platform", project.Platform, "/header/project/platform");
        String(writer, "runtimeIdentifier", project.RuntimeIdentifier == "" ? null : project.RuntimeIdentifier, "/header/project/runtimeIdentifier", nullable: true);
        String(writer, "buildVariantKey", project.BuildVariantKey, "/header/project/buildVariantKey");
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.WriteStartArray("resources");
        for (var index = 0; index < graph.Resources.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var resource = graph.Resources[index];
            var path = $"/resources/{index}";
            writer.WriteStartObject();
            String(writer, "name", resource.Name, path + "/name");
            writer.WriteStartArray("apiVersions");
            foreach (var version in resource.ApiVersions)
            {
                Text(version, path + "/apiVersions");
                writer.WriteStringValue(version);
            }

            writer.WriteEndArray();
            writer.WriteNumber("readableScopes", (int)resource.ReadableScopes);
            writer.WriteNumber("writableScopes", (int)resource.WritableScopes);
            Type("bodyTypeId", resource.Body);
            writer.WriteStartArray("resourceFunctions");
            for (var functionIndex = 0; functionIndex < resource.ResourceFunctions.Length; functionIndex++)
            {
                var function = resource.ResourceFunctions[functionIndex];
                var functionPath = $"{path}/resourceFunctions/{functionIndex}";
                writer.WriteStartObject();
                String(writer, "name", function.Name, functionPath + "/name");
                Type("inputTypeId", function.InputType);
                Type("outputTypeId", function.OutputType);
                String(writer, "description", function.Description, functionPath + "/description", nullable: true);
                Availability(function.Availability);
                Location(function.SourceLocation);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            Location(resource.SourceLocation);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteStartArray("configurationCandidates");
        for (var index = 0; index < graph.Configurations.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var candidate = graph.Configurations[index];
            var path = $"/configurationCandidates/{index}";
            writer.WriteStartObject();
            String(writer, "declaringTypeName", candidate.DeclaringTypeName, path + "/declaringTypeName");
            Location(candidate.SourceLocation);
            Type("schemaTypeId", candidate.Schema);
            writer.WriteStartArray("diagnostics");
            for (var diagnosticIndex = 0; diagnosticIndex < candidate.Diagnostics.Length; diagnosticIndex++)
            {
                var diagnostic = candidate.Diagnostics[diagnosticIndex];
                var diagnosticPath = $"{path}/diagnostics/{diagnosticIndex}";
                writer.WriteStartObject();
                String(writer, "code", diagnostic.Code, diagnosticPath + "/code");
                writer.WriteString("severity", diagnostic.Severity switch
                {
                    TypeGenDiagnosticSeverity.Error => "error",
                    TypeGenDiagnosticSeverity.Warning => "warning",
                    TypeGenDiagnosticSeverity.Info => "info",
                    TypeGenDiagnosticSeverity.Hidden => "hidden",
                    _ => throw new TypeGenerationManifestException(diagnosticPath + "/severity", "Unsupported diagnostic severity."),
                });
                String(writer, "message", diagnostic.Message, diagnosticPath + "/message");
                Location(diagnostic.SourceLocation);
                writer.WriteStartArray("relatedSourceLocationIds");
                foreach (var related in contribution.SourceProvenance.GetRelatedLocations(diagnostic))
                {
                    writer.WriteNumberValue(graph.LocationIds[related]);
                }

                writer.WriteEndArray();
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteStartArray("typeNodes");
        for (var index = 0; index < graph.Types.Count; index++)
        {
            Node(graph.Types[index], index);
        }

        writer.WriteEndArray();
        writer.WriteStartArray("sourceFiles");
        for (var index = 0; index < graph.Files.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var file = graph.Files[index];
            var path = $"/sourceFiles/{index}";
            writer.WriteStartObject();
            writer.WriteNumber("id", index + 1);
            String(writer, "path", file.Path, path + "/path");
            if (file.Checksum is { } checksum)
            {
                writer.WriteStartObject("checksum");
                String(writer, "algorithm", checksum.Algorithm, path + "/checksum/algorithm");
                String(writer, "value", checksum.Value, path + "/checksum/value");
                writer.WriteEndObject();
            }
            else
            {
                writer.WriteNull("checksum");
            }

            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteStartArray("sourceLocations");
        for (var index = 0; index < graph.Locations.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var location = graph.Locations[index];
            var entry = contribution.SourceProvenance.Locations[location];
            writer.WriteStartObject();
            writer.WriteNumber("id", index + 1);
            writer.WriteNumber("fileId", graph.FileIds[entry.File]);
            writer.WriteNumber("start", location.Start);
            writer.WriteNumber("length", location.Length);
            Coordinates(entry.Physical);
            if (entry.Mapped is { } mapped)
            {
                writer.WriteStartObject("mappedLocation");
                String(writer, "path", mapped.Path, $"/sourceLocations/{index}/mappedLocation/path");
                Coordinates(mapped);
                writer.WriteEndObject();
            }
            else
            {
                writer.WriteNull("mappedLocation");
            }

            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private void Node(TypeDefinition node, int index)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var path = $"/typeNodes/{index}";
        writer.WriteStartObject();
        writer.WriteNumber("id", index + 1);
        writer.WriteString("kind", node switch
        {
            AnyTypeDefinition => "any",
            NullTypeDefinition => "null",
            BooleanTypeDefinition => "boolean",
            IntegerTypeDefinition => "integer",
            StringTypeDefinition => "string",
            StringLiteralTypeDefinition => "stringLiteral",
            ArrayTypeDefinition => "array",
            ObjectTypeDefinition => "object",
            DiscriminatedObjectTypeDefinition => "discriminatedObject",
            UnionTypeDefinition => "union",
            _ => throw new TypeGenerationManifestException(path + "/kind", "Unknown type implementation."),
        });
        Location(node.SourceLocation);
        switch (node)
        {
            case IntegerTypeDefinition integer:
                Number("minValue", integer.MinValue);
                Number("maxValue", integer.MaxValue);
                break;
            case StringTypeDefinition text:
                writer.WriteBoolean("sensitive", text.Sensitive);
                Number("minLength", text.MinLength);
                Number("maxLength", text.MaxLength);
                String(writer, "pattern", text.Pattern, path + "/pattern", nullable: true);
                break;
            case StringLiteralTypeDefinition literal:
                String(writer, "value", literal.Value, path + "/value");
                break;
            case ArrayTypeDefinition array:
                Type("itemTypeId", array.ItemType);
                Number("minLength", array.MinLength);
                Number("maxLength", array.MaxLength);
                break;
            case ObjectTypeDefinition obj:
                String(writer, "name", obj.Name, path + "/name");
                Properties("properties", obj.Properties, path);
                Type("additionalPropertiesTypeId", obj.AdditionalProperties);
                writer.WriteBoolean("sensitive", obj.Sensitive);
                break;
            case DiscriminatedObjectTypeDefinition obj:
                String(writer, "name", obj.Name, path + "/name");
                String(writer, "discriminator", obj.Discriminator, path + "/discriminator");
                Properties("baseProperties", obj.BaseProperties, path);
                writer.WriteStartArray("cases");
                foreach (var pair in obj.Cases.OrderBy(pair => pair.Key, StringComparer.Ordinal))
                {
                    writer.WriteStartObject();
                    String(writer, "value", pair.Key, path + "/cases/value");
                    Type("typeId", pair.Value);
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
                break;
            case UnionTypeDefinition union:
                writer.WriteStartArray("elements");
                foreach (var element in union.Elements)
                {
                    writer.WriteStartObject();
                    Type("typeId", element.Type);
                    Availability(element.Availability);
                    Location(element.SourceLocation);
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
                break;
        }

        writer.WriteEndObject();
    }

    private void Properties(string name, ImmutableArray<PropertyDefinition> properties, string ownerPath)
    {
        writer.WriteStartArray(name);
        for (var index = 0; index < properties.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var property = properties[index];
            var path = $"{ownerPath}/{name}/{index}";
            writer.WriteStartObject();
            String(writer, "name", property.Name, path + "/name");
            Type("typeId", property.Type);
            writer.WriteNumber("flags", (int)property.Flags);
            String(writer, "description", property.Description, path + "/description", nullable: true);
            writer.WriteStartObject("versioning");
            var versioning = property.Versioning;
            Availability(versioning.Availability);
            if (versioning.NameChangedFrom is { } renamed)
            {
                writer.WriteStartObject("nameChangedFrom");
                String(writer, "atVersion", renamed.AtVersion, path + "/versioning/nameChangedFrom/atVersion");
                String(writer, "previousValue", renamed.PreviousValue, path + "/versioning/nameChangedFrom/previousValue");
                writer.WriteEndObject();
            }
            else
            {
                writer.WriteNull("nameChangedFrom");
            }

            if (versioning.TypeChangedFrom is { } retyped)
            {
                writer.WriteStartObject("typeChangedFrom");
                String(writer, "atVersion", retyped.AtVersion, path + "/versioning/typeChangedFrom/atVersion");
                Type("previousTypeId", retyped.PreviousValue);
                writer.WriteEndObject();
            }
            else
            {
                writer.WriteNull("typeChangedFrom");
            }

            if (versioning.RequiredChangedFrom is { } required)
            {
                writer.WriteStartObject("requiredChangedFrom");
                String(writer, "atVersion", required.AtVersion, path + "/versioning/requiredChangedFrom/atVersion");
                writer.WriteBoolean("previousValue", required.PreviousValue);
                writer.WriteEndObject();
            }
            else
            {
                writer.WriteNull("requiredChangedFrom");
            }

            writer.WriteEndObject();
            Location(property.SourceLocation);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    private void Availability(VersionAvailability availability)
    {
        writer.WriteStartObject("availability");
        writer.WriteString("addedAt", availability.AddedAt);
        writer.WriteString("removedAt", availability.RemovedAt);
        writer.WriteEndObject();
    }

    private void Coordinates(TypeGenerationSourceRange range)
    {
        writer.WriteNumber("startLine", range.StartLine);
        writer.WriteNumber("startColumn", range.StartColumn);
        writer.WriteNumber("endLine", range.EndLine);
        writer.WriteNumber("endColumn", range.EndColumn);
    }

    private void Type(string name, TypeDefinition? type)
    {
        if (type is null)
        {
            writer.WriteNull(name);
        }
        else
        {
            writer.WriteNumber(name, graph.TypeIds[type]);
        }
    }

    private void Location(SourceLocation? location)
    {
        if (location is null)
        {
            writer.WriteNull("sourceLocationId");
        }
        else
        {
            writer.WriteNumber("sourceLocationId", graph.LocationIds[location]);
        }
    }

    private void Number(string name, long? value)
    {
        if (value is { } number)
        {
            writer.WriteNumber(name, number);
        }
        else
        {
            writer.WriteNull(name);
        }
    }
}
