// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using Azure.Deployments.Extensibility.TypeGeneration.Diagnostics;
using Azure.Deployments.Extensibility.TypeGeneration.Semantics;
using static Azure.Deployments.Extensibility.TypeGeneration.Manifest.TypeGenerationManifestChecks;

namespace Azure.Deployments.Extensibility.TypeGeneration.Manifest;
internal sealed class TypeGenerationManifestReader(Action<TypeGenerationManifestStage> checkpoint, CancellationToken cancellationToken)
{
    private readonly List<(int Target, string Path, int? Owner, string? Kind)> typeReferences = [];
    private readonly List<(int Target, string Path)> sourceReferences = [];
    private readonly List<(int Target, string Path)> fileReferences = [];
    private Fields[] nodes = [];
    private Fields[] resources = [];
    private Fields[] candidates = [];
    private Fields[] files = [];
    private Fields[] locations = [];
    public static TypeGenerationDecodedContribution Decode(ReadOnlyMemory<byte> bytes, Action<TypeGenerationManifestStage> checkpoint, CancellationToken cancellationToken)
    {
        using var document = ParseDocument(bytes, cancellationToken);
        return new TypeGenerationManifestReader(checkpoint, cancellationToken).Read(new(document.RootElement, ""));
    }

    internal static JsonDocument ParseDocument(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
    {
        Require(bytes.Length >= 2 && bytes.Span[0] == '{' && bytes.Span[bytes.Length - 1] == '}', "/", "Expected one object without BOM or external whitespace.");
        Utf8(bytes.Span);
        try
        {
            var tokens = new Utf8JsonReader(bytes.Span, new JsonReaderOptions { MaxDepth = 64 });
            while (tokens.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (tokens.TokenType is JsonTokenType.String or JsonTokenType.PropertyName)
                {
                    EscapedUnicode(tokens.ValueSpan);
                }
            }

            return JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 64 });
        }
        catch (JsonException error)
        {
            throw new TypeGenerationManifestException(error.Path ?? "/", "Invalid JSON: " + error.Message, error);
        }
    }

    private TypeGenerationDecodedContribution Read(Fields root)
    {
        root.Expect("header", "resources", "configurationCandidates", "typeNodes", "sourceFiles", "sourceLocations");
        var header = root.Object("header");
        header.Expect("protocolVersion", "producerVersion", "project");
        Require(header.Int("protocolVersion") == 1, "/header/protocolVersion", "Only protocol 1 is supported.");
        var project = header.Object("project");
        project.Expect("projectPath", "assemblyName", "assemblyIdentity", "targetFramework", "configuration", "platform", "runtimeIdentifier", "buildVariantKey");
        var identity = new TypeGenerationProducerIdentity(project.String("projectPath"), project.String("assemblyName"), project.String("assemblyIdentity"), project.String("targetFramework"), project.String("configuration"), project.String("platform"), project.NullableString("runtimeIdentifier"), project.String("buildVariantKey"));
        Require(identity.RuntimeIdentifier != "", "/header/project/runtimeIdentifier", "An unset runtime identifier must be null.");
        var producer = new TypeGenerationProducerContext(header.String("producerVersion"), identity);
        Producer(producer);
        nodes = Table(root, "typeNodes");
        files = Table(root, "sourceFiles");
        locations = Table(root, "sourceLocations");
        resources = Records(root, "resources");
        candidates = Records(root, "configurationCandidates");
        for (var index = 0; index < nodes.Length; index++)
        {
            ValidateNode(nodes[index], index + 1);
        }

        foreach (var resource in resources)
        {
            ValidateResource(resource);
        }

        foreach (var candidate in candidates)
        {
            ValidateCandidate(candidate);
        }

        foreach (var file in files)
        {
            ValidateFile(file);
        }

        foreach (var location in locations)
        {
            ValidateLocation(location);
        }

        ValidateReferences();
        return Materialize(new(1, producer.ProducerVersion, identity));
    }

    private Fields[] Records(Fields parent, string name)
    {
        var values = parent.Array(name);
        var result = new Fields[values.Length];
        for (var index = 0; index < values.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            result[index] = new(values[index], $"{parent.Path}/{name}/{index}");
        }

        return result;
    }

    private Fields[] Table(Fields root, string name)
    {
        var values = Records(root, name);
        for (var index = 0; index < values.Length; index++)
        {
            Require(values[index].Int("id") == index + 1, values[index].At("id"), "IDs must be positive, contiguous and in table order.");
        }

        return values;
    }

    private void ValidateResource(Fields resource)
    {
        cancellationToken.ThrowIfCancellationRequested();
        resource.Expect("name", "apiVersions", "readableScopes", "writableScopes", "bodyTypeId", "resourceFunctions", "sourceLocationId");
        resource.String("name", nonempty: true);
        foreach (var item in resource.Array("apiVersions"))
        {
            Fields.StringValue(item, resource.At("apiVersions"), nonempty: true);
        }

        Flags(resource, "readableScopes");
        Flags(resource, "writableScopes");
        Reference(resource, "bodyTypeId", null, "object-like");
        Source(resource);
        foreach (var function in Records(resource, "resourceFunctions"))
        {
            function.Expect("name", "inputTypeId", "outputTypeId", "description", "availability", "sourceLocationId");
            function.String("name", nonempty: true);
            function.NullableString("description");
            Reference(function, "inputTypeId", null, nullable: true);
            Reference(function, "outputTypeId", null);
            Availability(function.Object("availability"));
            Source(function);
        }
    }

    private void ValidateCandidate(Fields candidate)
    {
        cancellationToken.ThrowIfCancellationRequested();
        candidate.Expect("declaringTypeName", "sourceLocationId", "schemaTypeId", "diagnostics");
        candidate.String("declaringTypeName", nonempty: true);
        Source(candidate);
        Reference(candidate, "schemaTypeId", null, "object-like", nullable: true);
        foreach (var diagnostic in Records(candidate, "diagnostics"))
        {
            diagnostic.Expect("code", "severity", "message", "sourceLocationId", "relatedSourceLocationIds");
            diagnostic.String("code", nonempty: true);
            Severity(diagnostic);
            diagnostic.String("message", nonempty: true);
            Source(diagnostic);
            var related = diagnostic.Array("relatedSourceLocationIds");
            for (var index = 0; index < related.Length; index++)
            {
                sourceReferences.Add((Fields.IntValue(related[index], $"{diagnostic.Path}/relatedSourceLocationIds/{index}"), $"{diagnostic.Path}/relatedSourceLocationIds/{index}"));
            }
        }
    }

    private void ValidateNode(Fields node, int owner)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var kind = node.String("kind");
        string[] fields = kind switch
        {
            "any" or "null" or "boolean" => [],
            "integer" => ["minValue", "maxValue"],
            "string" => ["sensitive", "minLength", "maxLength", "pattern"],
            "stringLiteral" => ["value"],
            "array" => ["itemTypeId", "minLength", "maxLength"],
            "object" => ["name", "properties", "additionalPropertiesTypeId", "sensitive"],
            "discriminatedObject" => ["name", "discriminator", "baseProperties", "cases"],
            "union" => ["elements"],
            _ => throw new TypeGenerationManifestException(node.At("kind"), "Unknown type kind."),
        };
        node.Expect(["id", "kind", "sourceLocationId", ..fields]);
        Source(node);
        switch (kind)
        {
            case "integer":
                node.NullableLong("minValue");
                node.NullableLong("maxValue");
                break;
            case "string":
                node.Boolean("sensitive");
                node.NullableLong("minLength");
                node.NullableLong("maxLength");
                node.NullableString("pattern");
                break;
            case "stringLiteral":
                node.String("value");
                break;
            case "array":
                Reference(node, "itemTypeId", owner);
                node.NullableLong("minLength");
                node.NullableLong("maxLength");
                break;
            case "object":
                node.String("name", nonempty: true);
                node.Boolean("sensitive");
                Reference(node, "additionalPropertiesTypeId", owner, nullable: true);
                ValidateProperties(node, "properties", owner);
                break;
            case "discriminatedObject":
                node.String("name", nonempty: true);
                node.String("discriminator", nonempty: true);
                ValidateProperties(node, "baseProperties", owner);
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var item in Records(node, "cases"))
                {
                    item.Expect("value", "typeId");
                    Require(seen.Add(item.String("value")), item.At("value"), "Repeated discriminator value.");
                    Reference(item, "typeId", owner, "object");
                }

                break;
            case "union":
                foreach (var element in Records(node, "elements"))
                {
                    element.Expect("typeId", "availability", "sourceLocationId");
                    Reference(element, "typeId", owner);
                    Availability(element.Object("availability"));
                    Source(element);
                }

                break;
        }
    }

    private void ValidateProperties(Fields node, string name, int owner)
    {
        foreach (var property in Records(node, name))
        {
            property.Expect("name", "typeId", "flags", "description", "versioning", "sourceLocationId");
            property.String("name", nonempty: true);
            property.NullableString("description");
            Flags(property, "flags");
            Reference(property, "typeId", owner);
            Source(property);
            var versioning = property.Object("versioning");
            versioning.Expect("availability", "nameChangedFrom", "typeChangedFrom", "requiredChangedFrom");
            Availability(versioning.Object("availability"));
            if (versioning.NullableObject("nameChangedFrom")is { } renamed)
            {
                renamed.Expect("atVersion", "previousValue");
                renamed.String("atVersion", nonempty: true);
                renamed.String("previousValue", nonempty: true);
            }

            if (versioning.NullableObject("typeChangedFrom")is { } retyped)
            {
                retyped.Expect("atVersion", "previousTypeId");
                retyped.String("atVersion", nonempty: true);
                Reference(retyped, "previousTypeId", owner);
            }

            if (versioning.NullableObject("requiredChangedFrom")is { } required)
            {
                required.Expect("atVersion", "previousValue");
                required.String("atVersion", nonempty: true);
                required.Boolean("previousValue");
            }
        }
    }

    private static void Availability(Fields availability)
    {
        availability.Expect("addedAt", "removedAt");
        var added = availability.NullableString("addedAt");
        var removed = availability.NullableString("removedAt");
        Text(added, availability.At("addedAt"), nullable: true, nonempty: true);
        Text(removed, availability.At("removedAt"), nullable: true, nonempty: true);
    }

    private void ValidateFile(Fields file)
    {
        cancellationToken.ThrowIfCancellationRequested();
        file.Expect("id", "path", "checksum");
        file.String("path");
        if (file.NullableObject("checksum")is { } checksum)
        {
            checksum.Expect("algorithm", "value");
            var algorithm = checksum.String("algorithm");
            Require(algorithm is "sha1" or "sha256", checksum.At("algorithm"), "Unsupported checksum algorithm.");
            Hex(checksum.String("value"), algorithm == "sha1" ? 40 : 64, checksum.At("value"));
        }
    }

    private void ValidateLocation(Fields location)
    {
        cancellationToken.ThrowIfCancellationRequested();
        location.Expect("id", "fileId", "start", "length", "startLine", "startColumn", "endLine", "endColumn", "mappedLocation");
        fileReferences.Add((location.Int("fileId"), location.At("fileId")));
        var start = location.Int("start");
        var length = location.Int("length");
        Require(start >= 0 && length >= 0 && (long)start + length <= int.MaxValue, location.Path, "Invalid or overflowing UTF-16 span.");
        ValidateRange(location);
        if (location.NullableObject("mappedLocation")is { } mapped)
        {
            mapped.Expect("path", "startLine", "startColumn", "endLine", "endColumn");
            mapped.String("path");
            ValidateRange(mapped);
        }
    }

    private static void ValidateRange(Fields range)
    {
        var startLine = range.Int("startLine");
        var startColumn = range.Int("startColumn");
        var endLine = range.Int("endLine");
        var endColumn = range.Int("endColumn");
        Require(startLine > 0 && startColumn > 0 && endLine > 0 && endColumn > 0 && (endLine > startLine || endLine == startLine && endColumn >= startColumn), range.Path, "Invalid source coordinate range.");
    }

    private static void Flags(Fields record, string name) => Require((record.Int(name) & ~31) == 0, record.At(name), "Unknown flag bits.");
    private void Reference(Fields record, string name, int? owner, string? kind = null, bool nullable = false)
    {
        if (nullable && record.IsNull(name))
        {
            return;
        }

        typeReferences.Add((record.Int(name), record.At(name), owner, kind));
    }

    private void Source(Fields record)
    {
        if (!record.IsNull("sourceLocationId"))
        {
            sourceReferences.Add((record.Int("sourceLocationId"), record.At("sourceLocationId")));
        }
    }

    private void ValidateReferences()
    {
        var edges = new List<int>[nodes.Length];
        for (var index = 0; index < edges.Length; index++)
        {
            edges[index] = [];
        }

        var pending = new Stack<int>();
        foreach (var reference in typeReferences)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Require(reference.Target > 0 && reference.Target <= nodes.Length, reference.Path, "Dangling type reference.");
            var actual = nodes[reference.Target - 1].String("kind");
            Require(reference.Kind is null || reference.Kind == actual || reference.Kind == "object-like" && actual is "object" or "discriminatedObject", reference.Path, "Wrong type reference target kind.");
            if (reference.Owner is { } owner)
            {
                edges[owner - 1].Add(reference.Target);
            }
            else
            {
                pending.Push(reference.Target);
            }
        }

        var visited = new HashSet<int>();
        while (pending.TryPop(out var id))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!visited.Add(id))
            {
                continue;
            }

            foreach (var target in edges[id - 1])
            {
                pending.Push(target);
            }
        }

        Require(visited.Count == nodes.Length, "/typeNodes", "Unreachable type node.");
        References(sourceReferences, locations.Length, "/sourceLocations");
        References(fileReferences, files.Length, "/sourceFiles");
        void References(List<(int Target, string Path)> references, int length, string table)
        {
            var reached = new HashSet<int>();
            foreach (var reference in references)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Require(reference.Target > 0 && reference.Target <= length, reference.Path, "Dangling source reference.");
                reached.Add(reference.Target);
            }

            Require(reached.Count == length, table, "Unreachable source entry.");
        }
    }

    private TypeGenerationDecodedContribution Materialize(TypeGenerationManifestHeader header)
    {
        var sourceFiles = files.Select(file => new TypeGenerationSourceFile(file.String("path"), file.NullableObject("checksum")is { } checksum ? new(checksum.String("algorithm"), checksum.String("value")) : null)).ToArray();
        var sourceLocations = new SourceLocation[locations.Length];
        var entries = ImmutableDictionary.CreateBuilder<SourceLocation, TypeGenerationSourceEntry>(ReferenceEqualityComparer.Instance);
        var related = ImmutableDictionary.CreateBuilder<TypeGenDiagnostic, ImmutableArray<SourceLocation>>(ReferenceEqualityComparer.Instance);
        for (var index = 0; index < locations.Length; index++)
        {
            checkpoint(TypeGenerationManifestStage.Allocate);
            var record = locations[index];
            var file = sourceFiles[record.Int("fileId") - 1];
            var location = new SourceLocation
            {
                FilePath = file.Path,
                Start = record.Int("start"),
                Length = record.Int("length")
            };
            sourceLocations[index] = location;
            entries.Add(location, new(file, Range(record, file.Path), record.NullableObject("mappedLocation")is { } mapped ? Range(mapped, mapped.String("path")) : null));
        }

        var types = new TypeDefinition[nodes.Length];
        for (var index = 0; index < nodes.Length; index++)
        {
            checkpoint(TypeGenerationManifestStage.Allocate);
            var node = nodes[index];
            var location = Location(node);
            types[index] = node.String("kind") switch
            {
                "any" => new AnyTypeDefinition
                {
                    SourceLocation = location
                },
                "null" => new NullTypeDefinition
                {
                    SourceLocation = location
                },
                "boolean" => new BooleanTypeDefinition
                {
                    SourceLocation = location
                },
                "integer" => new IntegerTypeDefinition
                {
                    SourceLocation = location,
                    MinValue = node.NullableLong("minValue"),
                    MaxValue = node.NullableLong("maxValue")
                },
                "string" => new StringTypeDefinition
                {
                    SourceLocation = location,
                    Sensitive = node.Boolean("sensitive"),
                    MinLength = node.NullableLong("minLength"),
                    MaxLength = node.NullableLong("maxLength"),
                    Pattern = node.NullableString("pattern")
                },
                "stringLiteral" => new StringLiteralTypeDefinition
                {
                    SourceLocation = location,
                    Value = node.String("value")
                },
                "array" => new ArrayTypeDefinition(true)
                {
                    SourceLocation = location,
                    MinLength = node.NullableLong("minLength"),
                    MaxLength = node.NullableLong("maxLength")
                },
                "object" => new ObjectTypeDefinition(node.String("name"))
                {
                    SourceLocation = location,
                    Sensitive = node.Boolean("sensitive")
                },
                "discriminatedObject" => new DiscriminatedObjectTypeDefinition(node.String("name"), node.String("discriminator"))
                {
                    SourceLocation = location
                },
                "union" => new UnionTypeDefinition(true)
                {
                    SourceLocation = location
                },
                _ => throw new InvalidOperationException("Validated node kind changed."),
            };
        }

        for (var index = 0; index < nodes.Length; index++)
        {
            checkpoint(TypeGenerationManifestStage.Link);
            var node = nodes[index];
            switch (types[index])
            {
                case ArrayTypeDefinition array:
                    array.CompleteGraph(Type(node, "itemTypeId"));
                    break;
                case ObjectTypeDefinition obj:
                    obj.CompleteGraph(Properties(node, "properties"), OptionalType(node, "additionalPropertiesTypeId"));
                    break;
                case DiscriminatedObjectTypeDefinition obj:
                    obj.CompleteGraph(Properties(node, "baseProperties"), Records(node, "cases").ToImmutableDictionary(item => item.String("value"), item => (ObjectTypeDefinition)Type(item, "typeId"), StringComparer.Ordinal));
                    break;
                case UnionTypeDefinition union:
                    union.CompleteGraph(Records(node, "elements").Select(element => new UnionElementDefinition { Type = Type(element, "typeId"), Availability = ReadAvailability(element.Object("availability")), SourceLocation = Location(element), }).ToImmutableArray());
                    break;
            }
        }

        var resourceTypes = resources.Select(resource => new ResourceTypeDefinition { Name = resource.String("name"), ApiVersions = resource.Array("apiVersions").Select(value => Fields.StringValue(value, resource.At("apiVersions"))).ToImmutableArray(), ReadableScopes = (ResourceScope)resource.Int("readableScopes"), WritableScopes = (ResourceScope)resource.Int("writableScopes"), Body = Type(resource, "bodyTypeId"), SourceLocation = Location(resource), ResourceFunctions = Records(resource, "resourceFunctions").Select(function => new ResourceFunctionDefinition { Name = function.String("name"), InputType = OptionalType(function, "inputTypeId"), OutputType = Type(function, "outputTypeId"), Description = function.NullableString("description"), Availability = ReadAvailability(function.Object("availability")), SourceLocation = Location(function), }).ToImmutableArray(), }).ToImmutableArray();
        var configurations = candidates.Select(candidate => new TypeGenerationConfigurationCandidate(candidate.String("declaringTypeName"), Location(candidate), OptionalType(candidate, "schemaTypeId"), Records(candidate, "diagnostics").Select(diagnostic =>
        {
            var value = new TypeGenDiagnostic(diagnostic.String("code"), Severity(diagnostic), diagnostic.String("message"), Location(diagnostic));
            var relatedLocations = diagnostic.Array("relatedSourceLocationIds").Select(item => sourceLocations[Fields.IntValue(item, diagnostic.At("relatedSourceLocationIds")) - 1]).ToImmutableArray();
            if (!relatedLocations.IsEmpty)
            {
                related.Add(value, relatedLocations);
            }

            return value;
        }).ToImmutableArray())).ToImmutableArray();
        var contribution = new TypeGenerationProjectContribution(resourceTypes, configurations, new(entries.ToImmutable(), related.ToImmutable()));
        var ids = new Dictionary<TypeDefinition, int>(ReferenceEqualityComparer.Instance);
        for (var index = 0; index < types.Length; index++)
        {
            ids.Add(types[index], index + 1);
        }

        checkpoint(TypeGenerationManifestStage.Validate);
        TypeGenerationManifestValidator.Validate(contribution, ids, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return new(header, contribution);
        SourceLocation? Location(Fields record) => record.IsNull("sourceLocationId") ? null : sourceLocations[record.Int("sourceLocationId") - 1];
        TypeDefinition Type(Fields record, string name) => types[record.Int(name) - 1];
        TypeDefinition? OptionalType(Fields record, string name) => record.IsNull(name) ? null : Type(record, name);
        ImmutableArray<PropertyDefinition> Properties(Fields owner, string name) => Records(owner, name).Select(property =>
        {
            var version = property.Object("versioning");
            return new PropertyDefinition
            {
                Name = property.String("name"),
                Type = Type(property, "typeId"),
                Flags = (PropertyFlags)property.Int("flags"),
                Description = property.NullableString("description"),
                SourceLocation = Location(property),
                Versioning = new()
                {
                    Availability = ReadAvailability(version.Object("availability")),
                    NameChangedFrom = version.NullableObject("nameChangedFrom")is { } renamed ? new()
                    {
                        AtVersion = renamed.String("atVersion"),
                        PreviousValue = renamed.String("previousValue")
                    }

                    : null,
                    TypeChangedFrom = version.NullableObject("typeChangedFrom")is { } retyped ? new()
                    {
                        AtVersion = retyped.String("atVersion"),
                        PreviousValue = Type(retyped, "previousTypeId")
                    }

                    : null,
                    RequiredChangedFrom = version.NullableObject("requiredChangedFrom")is { } required ? new()
                    {
                        AtVersion = required.String("atVersion"),
                        PreviousValue = required.Boolean("previousValue")
                    }

                    : null,
                },
            };
        }).ToImmutableArray();
    }

    private static TypeGenerationSourceRange Range(Fields source, string path) => new(path, source.Int("startLine"), source.Int("startColumn"), source.Int("endLine"), source.Int("endColumn"));
    private static VersionAvailability ReadAvailability(Fields value) => new()
    {
        AddedAt = value.NullableString("addedAt"),
        RemovedAt = value.NullableString("removedAt")
    };
    private static TypeGenDiagnosticSeverity Severity(Fields record) => record.String("severity") switch
    {
        "error" => TypeGenDiagnosticSeverity.Error,
        "warning" => TypeGenDiagnosticSeverity.Warning,
        "info" => TypeGenDiagnosticSeverity.Info,
        "hidden" => TypeGenDiagnosticSeverity.Hidden,
        _ => throw new TypeGenerationManifestException(record.At("severity"), "Unknown diagnostic severity."),
    };
    private static void EscapedUnicode(ReadOnlySpan<byte> value)
    {
        for (var index = 0; index < value.Length; index++)
        {
            if (value[index] != '\\')
            {
                continue;
            }

            index++;
            if (value[index] != 'u')
            {
                continue;
            }

            var code = ushort.Parse(System.Text.Encoding.ASCII.GetString(value.Slice(index + 1, 4).ToArray()), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            index += 4;
            if (code is >= 0xD800 and <= 0xDBFF)
            {
                Require(index + 6 < value.Length && value[index + 1] == '\\' && value[index + 2] == 'u', "/", "Unpaired JSON Unicode surrogate.");
                var low = ushort.Parse(System.Text.Encoding.ASCII.GetString(value.Slice(index + 3, 4).ToArray()), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                Require(low is >= 0xDC00 and <= 0xDFFF, "/", "Unpaired JSON Unicode surrogate.");
                index += 6;
            }
            else
            {
                Require(code is < 0xDC00 or > 0xDFFF, "/", "Unpaired JSON Unicode surrogate.");
            }
        }
    }

    internal sealed class Fields
    {
        private readonly Dictionary<string, JsonElement> values = new(StringComparer.Ordinal);
        public string Path { get; }

        public Fields(JsonElement value, string path)
        {
            Path = path;
            Require(value.ValueKind == JsonValueKind.Object, path, "Expected an object.");
            foreach (var property in value.EnumerateObject())
            {
                Require(values.TryAdd(property.Name, property.Value), At(property.Name), "Duplicate object member.");
            }
        }

        public string At(string name) => Pointer(Path, name);
        public void Expect(params string[] fields)
        {
            foreach (var field in fields)
            {
                Require(values.ContainsKey(field), At(field), "Missing required member.");
            }

            foreach (var key in values.Keys)
            {
                Require(fields.Contains(key, StringComparer.Ordinal), At(key), "Unknown member.");
            }
        }

        private JsonElement Get(string name)
        {
            Require(values.TryGetValue(name, out var value), At(name), "Missing required member.");
            return value;
        }

        public bool IsNull(string name) => Get(name).ValueKind == JsonValueKind.Null;
        public Fields Object(string name) => new(Get(name), At(name));
        public Fields? NullableObject(string name) => IsNull(name) ? null : Object(name);
        public JsonElement[] Array(string name)
        {
            var value = Get(name);
            Require(value.ValueKind == JsonValueKind.Array, At(name), "Expected an array.");
            return value.EnumerateArray().ToArray();
        }

        public string String(string name, bool nonempty = false) => StringValue(Get(name), At(name), nonempty);
        public string? NullableString(string name) => IsNull(name) ? null : String(name);
        public bool Boolean(string name)
        {
            var value = Get(name);
            Require(value.ValueKind is JsonValueKind.True or JsonValueKind.False, At(name), "Expected a Boolean.");
            return value.GetBoolean();
        }

        public int Int(string name) => IntValue(Get(name), At(name));
        public long? NullableLong(string name) => IsNull(name) ? null : LongValue(Get(name), At(name));
        public static string StringValue(JsonElement value, string path, bool nonempty = false)
        {
            Require(value.ValueKind == JsonValueKind.String, path, "Expected a string.");
            var text = value.GetString()!;
            Text(text, path, nonempty: nonempty);
            return text;
        }

        public static int IntValue(JsonElement value, string path)
        {
            var result = LongValue(value, path);
            Require(result is >= int.MinValue and <= int.MaxValue, path, "Integer is outside int32.");
            return (int)result;
        }

        private static long LongValue(JsonElement value, string path)
        {
            Require(value.ValueKind == JsonValueKind.Number, path, "Expected an integer token.");
            Require(value.GetRawText().IndexOfAny(['.', 'e', 'E']) < 0 && value.TryGetInt64(out _), path, "Expected an exact decimal int64 without fraction or exponent.");
            return value.GetInt64();
        }
    }
}
