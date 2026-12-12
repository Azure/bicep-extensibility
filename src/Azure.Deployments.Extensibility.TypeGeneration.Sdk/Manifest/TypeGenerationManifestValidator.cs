// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
using System.Collections.Immutable;
using Azure.Deployments.Extensibility.TypeGeneration.Diagnostics;
using Azure.Deployments.Extensibility.TypeGeneration.Semantics;
using static Azure.Deployments.Extensibility.TypeGeneration.Manifest.TypeGenerationManifestChecks;

namespace Azure.Deployments.Extensibility.TypeGeneration.Manifest;
internal static class TypeGenerationManifestValidator
{
    public static void Validate(TypeGenerationProjectContribution contribution, IReadOnlyDictionary<TypeDefinition, int> ids, CancellationToken cancellationToken)
    {
        foreach (var pair in ids)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = $"/typeNodes/{pair.Value - 1}";
            switch (pair.Key)
            {
                case IntegerTypeDefinition integer:
                    Require(integer.MinValue is null || integer.MaxValue is null || integer.MinValue <= integer.MaxValue, path, "Reversed integer bounds.");
                    break;
                case StringTypeDefinition text:
                    Lengths(text.MinLength, text.MaxLength, path);
                    Text(text.Pattern, path + "/pattern", nullable: true);
                    break;
                case StringLiteralTypeDefinition literal:
                    Text(literal.Value, path + "/value");
                    break;
                case ArrayTypeDefinition array:
                    Lengths(array.MinLength, array.MaxLength, path);
                    break;
                case ObjectTypeDefinition obj:
                    Text(obj.Name, path + "/name", nonempty: true);
                    Properties(obj.Properties, path + "/properties");
                    break;
                case DiscriminatedObjectTypeDefinition obj:
                    Text(obj.Name, path + "/name", nonempty: true);
                    Text(obj.Discriminator, path + "/discriminator", nonempty: true);
                    Properties(obj.BaseProperties, path + "/baseProperties");
                    Require(obj.Cases.Count > 0, path + "/cases", "At least one discriminator case is required.");
                    foreach (var key in obj.Cases.Keys)
                    {
                        Text(key, path + "/cases/value");
                    }

                    break;
                case UnionTypeDefinition union:
                    Require(!union.Elements.IsEmpty, path + "/elements", "A union cannot be empty.");
                    var literalUnion = union.Elements.All(element => element.Type is StringLiteralTypeDefinition or StringTypeDefinition);
                    var nullableUnion = union.Elements.Length == 2 && union.Elements.Count(element => element.Type is NullTypeDefinition) == 1;
                    Require(literalUnion || nullableUnion, path + "/elements", "Unsupported normalized union form.");
                    for (var index = 0; index < union.Elements.Length; index++)
                    {
                        Availability(union.Elements[index].Availability, $"{path}/elements/{index}/availability");
                    }

                    break;
            }
        }

        for (var index = 0; index < contribution.ResourceTypes.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var resource = contribution.ResourceTypes[index];
            var path = $"/resources/{index}";
            Text(resource.Name, path + "/name", nonempty: true);
            var versions = new HashSet<string>(StringComparer.Ordinal);
            foreach (var version in resource.ApiVersions)
            {
                Text(version, path + "/apiVersions", nonempty: true);
                Require(versions.Add(version), path + "/apiVersions", "Repeated API-version label.");
            }

            Require(((int)resource.ReadableScopes & ~31) == 0 && ((int)resource.WritableScopes & ~31) == 0, path, "Unknown resource scope bits.");
            ObjectRoot(resource.Body, path + "/bodyTypeId");
            Require(resource.ApiVersions.Length != 0 || resource.ResourceFunctions.IsEmpty, path + "/resourceFunctions", "Unversioned resources cannot declare functions.");
            foreach (var function in resource.ResourceFunctions)
            {
                Text(function.Name, path + "/resourceFunctions/name", nonempty: true);
                Text(function.Description, path + "/resourceFunctions/description", nullable: true);
                Availability(function.Availability, path + "/resourceFunctions/availability");
            }

            ValidateContext(resource.Body, resource.ResourceFunctions, resource.ApiVersions, path, ids, cancellationToken);
        }

        TypeGenerationRegistrationValidator.Validate(contribution.ResourceTypes, resource => resource.Name, resource => resource.ApiVersions, (_, message, _) => throw new TypeGenerationManifestException("/resources", message), cancellationToken);
        for (var index = 0; index < contribution.ConfigurationCandidates.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var candidate = contribution.ConfigurationCandidates[index];
            var path = $"/configurationCandidates/{index}";
            Text(candidate.DeclaringTypeName, path + "/declaringTypeName", nonempty: true);
            var errors = candidate.Diagnostics.Any(diagnostic => diagnostic.Severity == TypeGenDiagnosticSeverity.Error);
            Require(candidate.Schema is null ? errors : !errors, path, "A candidate must have either a valid schema or deferred errors, not both/neither.");
            for (var diagnosticIndex = 0; diagnosticIndex < candidate.Diagnostics.Length; diagnosticIndex++)
            {
                var diagnostic = candidate.Diagnostics[diagnosticIndex];
                Text(diagnostic.Code, $"{path}/diagnostics/{diagnosticIndex}/code", nonempty: true);
                Text(diagnostic.Message, $"{path}/diagnostics/{diagnosticIndex}/message", nonempty: true);
                Require(diagnostic.Severity is TypeGenDiagnosticSeverity.Error or TypeGenDiagnosticSeverity.Warning or TypeGenDiagnosticSeverity.Info or TypeGenDiagnosticSeverity.Hidden, $"{path}/diagnostics/{diagnosticIndex}/severity", "Unsupported diagnostic severity.");
            }

            if (candidate.Schema is { } schema)
            {
                ObjectRoot(schema, path + "/schemaTypeId");
                ValidateContext(schema, [], [], path, ids, cancellationToken);
            }
        }
    }

    public static void Source(SourceLocation location, TypeGenerationSourceEntry entry, string path, string filePath)
    {
        Require(entry is not null && entry.File is not null && entry.Physical is not null, path, "Incomplete source provenance.");
        Text(location.FilePath, filePath + "/path");
        Text(entry!.File.Path, filePath + "/path");
        Require(location.FilePath == entry.File.Path && entry.Physical.Path == entry.File.Path, path, "Source path/provenance mismatch.");
        Require(location.Start >= 0 && location.Length >= 0 && (long)location.Start + location.Length <= int.MaxValue, path, "Invalid or overflowing UTF-16 span.");
        Range(entry.Physical, path);
        if (entry.Mapped is { } mapped)
        {
            Range(mapped, path + "/mappedLocation");
        }

        if (entry.File.Checksum is { } checksum)
        {
            Require(checksum.Algorithm is "sha1" or "sha256", filePath + "/checksum/algorithm", "Unsupported checksum algorithm.");
            Text(checksum.Value, filePath + "/checksum/value");
            Hex(checksum.Value, checksum.Algorithm == "sha1" ? 40 : 64, filePath + "/checksum/value");
        }
    }

    private static void Range(TypeGenerationSourceRange range, string path)
    {
        Text(range.Path, path + "/path");
        Require(range.StartLine > 0 && range.StartColumn > 0 && range.EndLine > 0 && range.EndColumn > 0 && (range.EndLine > range.StartLine || range.EndLine == range.StartLine && range.EndColumn >= range.StartColumn), path, "Coordinates must be positive and ordered with an exclusive end.");
    }

    private static void ObjectRoot(TypeDefinition type, string path) => Require(type is ObjectTypeDefinition or DiscriminatedObjectTypeDefinition, path, "The root must be object-like.");
    private static void Lengths(long? min, long? max, string path) => Require(!(min < 0 || max < 0 || min.HasValue && max.HasValue && min > max), path, "Length bounds must be nonnegative and ordered.");
    private static void Availability(VersionAvailability? availability, string path)
    {
        Require(availability is not null, path, "Availability is required.");
        Text(availability!.AddedAt, path + "/addedAt", nullable: true, nonempty: true);
        Text(availability.RemovedAt, path + "/removedAt", nullable: true, nonempty: true);
    }

    private static void Properties(ImmutableArray<PropertyDefinition> properties, string path)
    {
        for (var index = 0; index < properties.Length; index++)
        {
            var property = properties[index];
            var current = $"{path}/{index}";
            Text(property.Name, current + "/name", nonempty: true);
            Text(property.Description, current + "/description", nullable: true);
            Require(((int)property.Flags & ~31) == 0, current + "/flags", "Unknown property flag bits.");
            Availability(property.Versioning.Availability, current + "/versioning/availability");
            if (property.Versioning.NameChangedFrom is { } renamed)
            {
                Text(renamed.AtVersion, current + "/versioning/nameChangedFrom/atVersion", nonempty: true);
                Text(renamed.PreviousValue, current + "/versioning/nameChangedFrom/previousValue", nonempty: true);
            }

            if (property.Versioning.TypeChangedFrom is { } retyped)
            {
                Text(retyped.AtVersion, current + "/versioning/typeChangedFrom/atVersion", nonempty: true);
            }

            if (property.Versioning.RequiredChangedFrom is { } required)
            {
                Text(required.AtVersion, current + "/versioning/requiredChangedFrom/atVersion", nonempty: true);
            }
        }
    }

    private static void ValidateContext(TypeDefinition body, ImmutableArray<ResourceFunctionDefinition> functions, ImmutableArray<string> versions, string rootPath, IReadOnlyDictionary<TypeDefinition, int> ids, CancellationToken cancellationToken)
    {
        var timeline = versions.Select((value, index) => (value, index)).ToDictionary(pair => pair.value, pair => pair.index, StringComparer.Ordinal);
        var pending = new Stack<TypeDefinition>();
        var visited = new HashSet<TypeDefinition>(ReferenceEqualityComparer.Instance);
        pending.Push(body);
        for (var index = 0; index < functions.Length; index++)
        {
            var function = functions[index];
            Bounds(function.Availability, $"{rootPath}/resourceFunctions/{index}/availability");
            if (function.InputType is { } input)
            {
                pending.Push(input);
            }

            pending.Push(function.OutputType);
        }

        for (var version = 0; version < Math.Max(1, versions.Length); version++)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var function in functions.Where(function => Active(function.Availability, version)))
            {
                Require(names.Add(function.Name), rootPath + "/resourceFunctions", "Function names overlap in an owning API version.");
            }
        }

        while (pending.TryPop(out var node))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!visited.Add(node))
            {
                continue;
            }

            var path = $"/typeNodes/{ids[node] - 1}";
            var properties = node switch
            {
                ObjectTypeDefinition obj => obj.Properties,
                DiscriminatedObjectTypeDefinition obj => obj.BaseProperties,
                _ => ImmutableArray<PropertyDefinition>.Empty,
            };
            var propertyField = node is DiscriminatedObjectTypeDefinition ? "baseProperties" : "properties";
            for (var index = 0; index < properties.Length; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var property = properties[index];
                var current = $"{path}/{propertyField}/{index}/versioning";
                Bounds(property.Versioning.Availability, current + "/availability");
                if (property.Versioning.NameChangedFrom is { } name)
                {
                    Boundary(name.AtVersion, current + "/nameChangedFrom/atVersion");
                }

                if (property.Versioning.TypeChangedFrom is { } type)
                {
                    Boundary(type.AtVersion, current + "/typeChangedFrom/atVersion");
                }

                if (property.Versioning.RequiredChangedFrom is { } required)
                {
                    Boundary(required.AtVersion, current + "/requiredChangedFrom/atVersion");
                }
            }

            if (node is UnionTypeDefinition union)
            {
                for (var index = 0; index < union.Elements.Length; index++)
                {
                    Bounds(union.Elements[index].Availability, $"{path}/elements/{index}/availability");
                }
            }

            foreach (var child in TypeGenerationManifestGraph.Edges(node))
            {
                pending.Push(child);
            }
        }

        for (var version = 0; version < Math.Max(1, versions.Length); version++)
        {
            visited.Clear();
            pending.Push(body);
            foreach (var function in functions.Where(function => Active(function.Availability, version)))
            {
                if (function.InputType is { } input)
                {
                    pending.Push(input);
                }

                pending.Push(function.OutputType);
            }

            while (pending.TryPop(out var node))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!visited.Add(node))
                {
                    continue;
                }

                var path = $"/typeNodes/{ids[node] - 1}";
                var properties = node switch
                {
                    ObjectTypeDefinition obj => obj.Properties,
                    DiscriminatedObjectTypeDefinition obj => obj.BaseProperties,
                    _ => ImmutableArray<PropertyDefinition>.Empty,
                };
                var propertyField = node is DiscriminatedObjectTypeDefinition ? "baseProperties" : "properties";
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in properties.Where(property => Active(property.Versioning.Availability, version)))
                {
                    var name = property.Versioning.NameChangedFrom is { } transition && version < timeline[transition.AtVersion] ? transition.PreviousValue : property.Name;
                    Require(names.Add(name), path + "/" + propertyField, "Property names overlap after projection for the owning timeline.");
                    pending.Push(property.Versioning.TypeChangedFrom is { } changed && version < timeline[changed.AtVersion] ? changed.PreviousValue : property.Type);
                }

                if (node is ArrayTypeDefinition array)
                {
                    pending.Push(array.ItemType);
                }

                if (node is ObjectTypeDefinition { AdditionalProperties: { } additional })
                {
                    pending.Push(additional);
                }

                if (node is DiscriminatedObjectTypeDefinition discriminated)
                {
                    foreach (var variant in discriminated.Cases.Values)
                    {
                        pending.Push(variant);
                    }
                }

                if (node is UnionTypeDefinition current)
                {
                    var active = current.Elements.Where(element => Active(element.Availability, version)).ToArray();
                    Require(active.Length > 0, path + "/elements", "An owning API version has an empty union.");
                    var literals = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var literal in active.Select(element => element.Type).OfType<StringLiteralTypeDefinition>())
                    {
                        Require(literals.Add(literal.Value), path + "/elements", "Literal values overlap in an owning API version.");
                    }

                    foreach (var element in active)
                    {
                        pending.Push(element.Type);
                    }
                }
            }
        }

        int Boundary(string value, string path)
        {
            Require(timeline.TryGetValue(value, out var index), path, $"Version boundary '{value}' is absent from the owning timeline.");
            return index;
        }

        void Bounds(VersionAvailability availability, string path)
        {
            var start = availability.AddedAt is null ? (int? )null : Boundary(availability.AddedAt, path + "/addedAt");
            var end = availability.RemovedAt is null ? (int? )null : Boundary(availability.RemovedAt, path + "/removedAt");
            Require(start is null || end is null || start < end, path, "AddedAt must precede RemovedAt in the owning timeline.");
        }

        bool Active(VersionAvailability availability, int version) => (availability.AddedAt is null || version >= timeline[availability.AddedAt]) && (availability.RemovedAt is null || version < timeline[availability.RemovedAt]);
    }
}
