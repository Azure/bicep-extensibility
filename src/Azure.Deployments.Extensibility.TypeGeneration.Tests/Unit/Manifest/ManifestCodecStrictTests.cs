// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Azure.Deployments.Extensibility.TypeGeneration.Manifest;
using Azure.Deployments.Extensibility.TypeGeneration.Semantics;
using Azure.Deployments.Extensibility.TypeGeneration.Tests.Support;
using Xunit;

namespace Azure.Deployments.Extensibility.TypeGeneration.Tests.Unit.Manifest;

public partial class ManifestCodecTests
{
    [Theory]
    [InlineData("leading")]
    [InlineData("trailing")]
    [InlineData("bom")]
    [InlineData("comment")]
    [InlineData("comma")]
    [InlineData("multiple")]
    [InlineData("utf8")]
    [InlineData("surrogate-high")]
    [InlineData("surrogate-low")]
    [InlineData("depth")]
    [InlineData("envelope")]
    public void InvalidRawDocuments_NeverProduceAContribution(string scenario)
    {
        var bytes = Fixture("Utilities");
        var text = Encoding.UTF8.GetString(bytes);
        bytes = scenario switch
        {
            "leading" => Encoding.UTF8.GetBytes(" " + text),
            "trailing" => Encoding.UTF8.GetBytes(text + "\n"),
            "bom" => [0xEF, 0xBB, 0xBF, .. bytes],
            "comment" => Encoding.UTF8.GetBytes(text.Replace("\"header\":", "/*bad*/\"header\":", StringComparison.Ordinal)),
            "comma" => Encoding.UTF8.GetBytes(text[..^1] + ",}"),
            "multiple" => Encoding.UTF8.GetBytes(text + "{}"),
            "utf8" => Encoding.UTF8.GetBytes(text).Select(value => value == (byte)'U' ? (byte)0xFF : value).ToArray(),
            "surrogate-high" => Encoding.UTF8.GetBytes(text.Replace("\"Release\"", "\"\\uD800\"", StringComparison.Ordinal)),
            "surrogate-low" => Encoding.UTF8.GetBytes(text.Replace("\"Release\"", "\"\\uDC00\"", StringComparison.Ordinal)),
            "depth" => Encoding.UTF8.GetBytes("{\"x\":" + new string('[', 65) + "0" + new string(']', 65) + "}"),
            "envelope" => Encoding.UTF8.GetBytes("{\"payload\":" + text + ",\"binding\":{}}"),
            _ => throw new InvalidOperationException(),
        };
        AssertProtocolFailure(bytes);
    }

    [Theory]
    [InlineData("root")]
    [InlineData("header")]
    [InlineData("project")]
    [InlineData("resource")]
    [InlineData("node")]
    [InlineData("property")]
    [InlineData("versioning")]
    [InlineData("availability")]
    [InlineData("source-location")]
    [InlineData("diagnostic")]
    public void DuplicateMembers_AreRejectedAtEverySchemaLayer(string layer)
    {
        var text = JsonNode.Parse(Fixture(layer == "diagnostic" ? "Shared.Models" : "Storage.Models"))!.ToJsonString();
        var member = layer switch
        {
            "root" => "\"resources\":[",
            "header" => "\"protocolVersion\":1",
            "project" => "\"configuration\":\"Release\"",
            "resource" => "\"readableScopes\":31",
            "node" => "\"kind\":\"object\"",
            "property" => "\"flags\":17",
            "versioning" => "\"nameChangedFrom\":null",
            "availability" => "\"addedAt\":null",
            "source-location" => "\"fileId\":1",
            _ => "\"severity\":\"error\"",
        };
        var replacement = layer == "root" ? "\"resources\":[],\"resources\":[" : member + "," + member;
        var altered = text.Replace(member, replacement, StringComparison.Ordinal);
        Assert.NotEqual(text, altered);
        AssertProtocolFailure(Encoding.UTF8.GetBytes(altered));
    }

    [Theory]
    [InlineData("missing-null")]
    [InlineData("unknown-root")]
    [InlineData("wrong-case")]
    [InlineData("null-array")]
    [InlineData("id-string")]
    [InlineData("id-overflow")]
    [InlineData("id-fraction")]
    [InlineData("id-exponent")]
    [InlineData("bound-overflow")]
    [InlineData("bound-fraction")]
    [InlineData("scope")]
    [InlineData("property-flags")]
    [InlineData("kind")]
    [InlineData("blank-version")]
    [InlineData("duplicate-version")]
    [InlineData("digest")]
    [InlineData("relative-project")]
    [InlineData("unnormalized-project")]
    [InlineData("empty-rid")]
    [InlineData("protocol")]
    [InlineData("missing-producer")]
    public void ClosedSchemaAndScalarTypes_AreStrict(string scenario)
    {
        var node = JsonNode.Parse(Fixture("Storage.Models"))!;
        var first = node["typeNodes"]![0]!;
        switch (scenario)
        {
            case "missing-null": node["header"]!["project"]!.AsObject().Remove("runtimeIdentifier"); break;
            case "unknown-root": node["bad/name~value"] = true; break;
            case "wrong-case": node["Header"] = node["header"]!.DeepClone(); node.AsObject().Remove("header"); break;
            case "null-array": node["resources"] = null; break;
            case "id-string": first["id"] = "1"; break;
            case "id-overflow": first["id"] = 2147483648L; break;
            case "id-fraction": first["id"] = JsonNode.Parse("1.0"); break;
            case "id-exponent": first["id"] = JsonNode.Parse("1e0"); break;
            case "bound-overflow":
            case "bound-fraction":
                var scalar = node["typeNodes"]![1]!;
                scalar.AsObject().Clear();
                scalar["id"] = 2; scalar["kind"] = "integer"; scalar["sourceLocationId"] = null;
                scalar["minValue"] = scenario == "bound-overflow" ? JsonNode.Parse("-9223372036854775809") : JsonNode.Parse("2.0");
                scalar["maxValue"] = null;
                break;
            case "scope": node["resources"]![0]!["readableScopes"] = 32; break;
            case "property-flags": first["properties"]![0]!["flags"] = -1; break;
            case "kind": first["kind"] = "System.String"; break;
            case "blank-version": node["resources"]![0]!["apiVersions"] = new JsonArray(" "); break;
            case "duplicate-version": node["resources"]![0]!["apiVersions"] = new JsonArray("v1", "v1"); break;
            case "digest": node["header"]!["project"]!["buildVariantKey"] = "sha256:" + new string('A', 64); break;
            case "relative-project": node["header"]!["project"]!["projectPath"] = "relative.csproj"; break;
            case "unnormalized-project": node["header"]!["project"]!["projectPath"] = "/repo//Models.csproj"; break;
            case "empty-rid": node["header"]!["project"]!["runtimeIdentifier"] = ""; break;
            case "protocol": node["header"]!["protocolVersion"] = 2; break;
            case "missing-producer": node["header"]!.AsObject().Remove("producerVersion"); break;
        }
        var error = AssertProtocolFailure(Bytes(node));
        if (scenario == "unknown-root") Assert.Equal("/bad~1name~0value", error.FieldPath);
    }

    [Theory]
    [InlineData("duplicate-id")]
    [InlineData("gap")]
    [InlineData("order")]
    [InlineData("zero")]
    [InlineData("negative")]
    [InlineData("body")]
    [InlineData("property")]
    [InlineData("array")]
    [InlineData("union")]
    [InlineData("additional")]
    [InlineData("historical")]
    [InlineData("function-input")]
    [InlineData("function-output")]
    [InlineData("case")]
    [InlineData("orphan")]
    public void GraphAddressesAndEveryEdgeRole_AreValidated(string scenario)
    {
        var encoded = new TypeGenerationManifestCodec().Encode(FullGraph(), Context);
        var json = JsonNode.Parse(encoded.Utf8Json.AsSpan())!;
        var nodes = json["typeNodes"]!.AsArray();
        JsonNode Find(string kind) => nodes.First(node => (string)node!["kind"]! == kind)!;
        switch (scenario)
        {
            case "duplicate-id": nodes[1]!["id"] = 1; break;
            case "gap": nodes[1]!["id"] = 100; break;
            case "order": nodes[0]!["id"] = 2; nodes[1]!["id"] = 1; break;
            case "zero": nodes[0]!["id"] = 0; break;
            case "negative": nodes[0]!["id"] = -1; break;
            case "body": json["resources"]![0]!["bodyTypeId"] = 999; break;
            case "property": Find("object")["properties"]![0]!["typeId"] = 999; break;
            case "array": Find("array")["itemTypeId"] = 999; break;
            case "union": Find("union")["elements"]![0]!["typeId"] = 999; break;
            case "additional": nodes.First(node => (string)node!["kind"]! == "object" && node["additionalPropertiesTypeId"] is not null)!["additionalPropertiesTypeId"] = 999; break;
            case "historical": Find("object")["properties"]![2]!["versioning"]!["typeChangedFrom"]!["previousTypeId"] = 999; break;
            case "function-input": json["resources"]![0]!["resourceFunctions"]![1]!["inputTypeId"] = 999; break;
            case "function-output": json["resources"]![0]!["resourceFunctions"]![0]!["outputTypeId"] = 999; break;
            case "case": Find("discriminatedObject")["cases"]![0]!["typeId"] = 999; break;
            case "orphan": nodes.Add(new JsonObject { ["id"] = nodes.Count + 1, ["kind"] = "any", ["sourceLocationId"] = null }); break;
        }
        AssertProtocolFailure(Bytes(json));
    }

    [Theory]
    [InlineData("orphan-file")]
    [InlineData("orphan-location")]
    [InlineData("missing-file")]
    [InlineData("missing-location")]
    [InlineData("overflow")]
    [InlineData("coordinates")]
    [InlineData("checksum")]
    [InlineData("checksum-unknown")]
    [InlineData("mapped-missing")]
    public void SourceTables_AreClosedAndDoNotRepairInvalidRanges(string scenario)
    {
        var json = JsonNode.Parse(Fixture("Storage.Models"))!;
        var files = json["sourceFiles"]!.AsArray();
        var locations = json["sourceLocations"]!.AsArray();
        switch (scenario)
        {
            case "orphan-file": files.Add(new JsonObject { ["id"] = 2, ["path"] = "unused.cs", ["checksum"] = null }); break;
            case "orphan-location": var extra = locations[0]!.DeepClone(); extra["id"] = locations.Count + 1; locations.Add(extra); break;
            case "missing-file": locations[0]!["fileId"] = 2; break;
            case "missing-location": json["resources"]![0]!["sourceLocationId"] = 999; break;
            case "overflow": locations[0]!["start"] = int.MaxValue; locations[0]!["length"] = 1; break;
            case "coordinates": locations[0]!["endLine"] = 1; break;
            case "checksum": files[0]!["checksum"] = new JsonObject { ["algorithm"] = "sha1", ["value"] = new string('A', 40) }; break;
            case "checksum-unknown": files[0]!["checksum"] = new JsonObject { ["algorithm"] = "md5", ["value"] = new string('a', 32) }; break;
            case "mapped-missing": locations[0]!["mappedLocation"] = new JsonObject { ["path"] = "logical.cs", ["startLine"] = 1 }; break;
        }
        AssertProtocolFailure(Bytes(json));
    }

    [Theory]
    [InlineData("scalar-root")]
    [InlineData("error-with-schema")]
    [InlineData("neither")]
    [InlineData("severity")]
    [InlineData("case-kind")]
    [InlineData("case-duplicate")]
    public void CandidateOutcomeAndTargetKinds_AreRequired(string scenario)
    {
        var json = JsonNode.Parse(Fixture(scenario is "neither" or "severity" ? "Shared.Models" : "Storage.Models"))!;
        switch (scenario)
        {
            case "scalar-root": json["configurationCandidates"]![0]!["schemaTypeId"] = 2; break;
            case "error-with-schema": json["configurationCandidates"]![0]!["diagnostics"] = new JsonArray(new JsonObject
                { ["code"] = "TG1501", ["severity"] = "error", ["message"] = "Error.", ["sourceLocationId"] = null, ["relatedSourceLocationIds"] = new JsonArray() }); break;
            case "neither": json["configurationCandidates"]![0]!["diagnostics"]![0]!["severity"] = "warning"; break;
            case "severity": json["configurationCandidates"]![0]!["diagnostics"]![0]!["severity"] = "fatal"; break;
            default:
                json = JsonNode.Parse(new TypeGenerationManifestCodec().Encode(FullGraph(), Context).Utf8Json.AsSpan())!;
                var choice = json["typeNodes"]!.AsArray().Single(node => (string)node!["kind"]! == "discriminatedObject")!;
                if (scenario == "case-kind") choice["cases"]![0]!["typeId"] = (int)json["typeNodes"]!.AsArray().First(node => (string)node!["kind"]! == "string")!["id"]!;
                else choice["cases"]![1]!["value"] = choice["cases"]![0]!["value"]!.DeepClone();
                break;
        }
        AssertProtocolFailure(Bytes(json));
    }

    [Theory]
    [InlineData("unknown-boundary")]
    [InlineData("reversed-availability")]
    [InlineData("shared-owning-timeline")]
    [InlineData("configuration-history")]
    [InlineData("projected-name-conflict")]
    [InlineData("unversioned-function")]
    public void VersionValidity_IsCheckedPerOwningContext(string scenario)
    {
        var property = Prop("current", new StringTypeDefinition()) with
        {
            Versioning = new() { NameChangedFrom = new() { AtVersion = "v2", PreviousValue = "previous" } },
        };
        var body = Obj("Body", property);
        var contribution = Contribution(body);
        contribution = scenario switch
        {
            "unknown-boundary" => Contribution(Obj("Body", property with { Versioning = property.Versioning with { TypeChangedFrom = new() { AtVersion = "unknown", PreviousValue = new BooleanTypeDefinition() } } })),
            "reversed-availability" => Contribution(Obj("Body", property with { Versioning = property.Versioning with { Availability = new() { AddedAt = "v2", RemovedAt = "v1" } } })),
            "shared-owning-timeline" => contribution with { ResourceTypes = [contribution.ResourceTypes[0], Resource("Other", body, ["v1", "v3"])] },
            "configuration-history" => contribution with { ConfigurationCandidates = [new("Config", null, body, [])] },
            "projected-name-conflict" => Contribution(Obj("Body", property, Prop("previous", new BooleanTypeDefinition()))),
            _ => contribution with { ResourceTypes = [Resource("R", body, []) with { ResourceFunctions = [new() { Name = "get", OutputType = new StringTypeDefinition() }] }] },
        };
        Assert.Throws<TypeGenerationManifestException>(() => new TypeGenerationManifestCodec().Encode(contribution, Context));
    }

    [Fact]
    public void DecoderChecksSharedHistoryAgainstEachOwningTimelineWithAnExactPointer()
    {
        var body = Obj("Body", Prop("value", new StringTypeDefinition()) with
        {
            Versioning = new() { TypeChangedFrom = new() { AtVersion = "v2", PreviousValue = new BooleanTypeDefinition() } },
        });
        var input = Contribution(body) with { ResourceTypes = [Resource("A", body, ["v1", "v2"]), Resource("B", body, ["v1", "v2"])] };
        var encoded = new TypeGenerationManifestCodec().Encode(input, Context);
        var json = JsonNode.Parse(encoded.Utf8Json.AsSpan())!;
        json["resources"]![1]!["apiVersions"] = new JsonArray("v1", "v3");
        var error = AssertProtocolFailure(Bytes(json));
        Assert.Equal("/typeNodes/0/properties/0/versioning/typeChangedFrom/atVersion", error.FieldPath);
    }

    [Theory]
    [InlineData("scope")]
    [InlineData("function")]
    [InlineData("discriminator")]
    [InlineData("history")]
    [InlineData("string-constraint")]
    [InlineData("array-constraint")]
    [InlineData("any")]
    public void FullWireFeatures_AreNotSilentlyAcceptedByThePhaseOneProfile(string feature)
    {
        var contribution = Contribution(Obj("Body", Prop("value", new StringTypeDefinition())));
        contribution = feature switch
        {
            "scope" => contribution with { ResourceTypes = [contribution.ResourceTypes[0] with { ReadableScopes = ResourceScope.None }] },
            "function" => contribution with { ResourceTypes = [contribution.ResourceTypes[0] with { ResourceFunctions = [new() { Name = "get", OutputType = new StringTypeDefinition() }] }] },
            "discriminator" => Contribution(new DiscriminatedObjectTypeDefinition
                { Name = "D", Discriminator = "kind", BaseProperties = [], Cases = ImmutableDictionary<string, ObjectTypeDefinition>.Empty.Add("a", Obj("A")) }),
            "history" => Contribution(Obj("Body", Prop("value", new StringTypeDefinition()) with { Versioning = new() { Availability = new() { AddedAt = "v2" } } })),
            "string-constraint" => Contribution(Obj("Body", Prop("value", new StringTypeDefinition { Pattern = "x", MinLength = 1 }))),
            "array-constraint" => Contribution(Obj("Body", Prop("value", new ArrayTypeDefinition { ItemType = new StringTypeDefinition(), MaxLength = 5 }))),
            _ => Contribution(Obj("Body", Prop("value", new AnyTypeDefinition()))),
        };
        var codec = new TypeGenerationManifestCodec();
        var bytes = codec.Encode(contribution, Context).Utf8Json;
        ManifestGraphAssert.Equivalent(contribution, codec.DecodePayload(bytes.AsMemory()).Contribution);
        Assert.Throws<TypeGenerationManifestException>(() => codec.EncodeForProduction(contribution, Context, "1.0.0"));
        Assert.Throws<TypeGenerationManifestException>(() => codec.DecodeForProduction(bytes.AsMemory(), "1.0.0"));
    }

    [Fact]
    public void ProductionCompatibility_RequiresExactVersionAndSupportedFrameworkWithoutLeakingProperties()
    {
        var codec = new TypeGenerationManifestCodec();
        var empty = new TypeGenerationProjectContribution([], [], Diagnostics.TypeGenerationSourceProvenance.Empty);
        var context = Context with { Project = Context.Project with { TargetFramework = "net8.0" } };
        var bytes = codec.Encode(empty, context).Utf8Json;
        Assert.Throws<TypeGenerationManifestException>(() => codec.DecodeForProduction(bytes.AsMemory(), "1.0.0"));
        var mismatch = Assert.Throws<TypeGenerationManifestException>(() => codec.DecodeForProduction(Fixture("Utilities"), "2.0.0"));
        Assert.Contains("Align Build Package versions", mismatch.Message);
        var key = TypeGenerationManifestCodec.BuildVariantKey([KeyValuePair.Create("PrivateSetting", "fixture-private-value")]);
        var payload = codec.Encode(empty, Context with { Project = Context.Project with { BuildVariantKey = key } });
        Assert.DoesNotContain("fixture-private-value", Encoding.UTF8.GetString(payload.Utf8Json.AsSpan()));
    }

    [Theory]
    [InlineData("Traverse")]
    [InlineData("Write")]
    [InlineData("Validate")]
    public void EncodingCancellation_DoesNotReturnPartialBytes(string stage)
    {
        using var cancellation = new CancellationTokenSource();
        var codec = new TypeGenerationManifestCodec(current => { if (current.ToString() == stage) cancellation.Cancel(); });
        Assert.Throws<OperationCanceledException>(() => codec.Encode(Contribution(Obj("Body")), Context, cancellation.Token));
        Assert.NotEmpty(new TypeGenerationManifestCodec().Encode(Contribution(Obj("Body")), Context).Utf8Json);
    }

    [Theory]
    [InlineData("Parse")]
    [InlineData("Allocate")]
    [InlineData("Link")]
    [InlineData("Validate")]
    public void DecodingCancellationAndInjectedFailure_DoNotExposePartialGraphs(string stage)
    {
        using var cancellation = new CancellationTokenSource();
        var visits = 0;
        var cancel = new TypeGenerationManifestCodec(current =>
        {
            if (current.ToString() == stage && (++visits == 2 || stage is "Parse" or "Validate")) cancellation.Cancel();
        });
        Assert.Throws<OperationCanceledException>(() => cancel.DecodePayload(Fixture("Storage.Models"), cancellation.Token));
        var enabled = true;
        visits = 0;
        var failing = new TypeGenerationManifestCodec(current =>
        {
            if (enabled && current.ToString() == stage && (++visits == 2 || stage is "Parse" or "Validate"))
                throw new InvalidOperationException("Injected construction/checkpoint failure.");
        });
        Assert.Throws<InvalidOperationException>(() => failing.DecodePayload(Fixture("Storage.Models")));
        enabled = false;
        Assert.Single(failing.DecodePayload(Fixture("Storage.Models")).Contribution.ResourceTypes);
    }

    [Fact]
    public void EncoderRejectsInvalidUnicodeAndUnsupportedOrIncompleteGraphs()
    {
        var codec = new TypeGenerationManifestCodec();
        Assert.Throws<TypeGenerationManifestException>(() => codec.Encode(Contribution(Obj("Body", Prop("value", new StringTypeDefinition { Pattern = "\uD800" }))), Context));
        Assert.Throws<TypeGenerationManifestException>(() => codec.Encode(Contribution(Obj("Body", Prop("value", new UnknownType()))), Context));
        Assert.Throws<TypeGenerationManifestException>(() => codec.Encode(Contribution(new ObjectTypeDefinition { Name = "Body", Properties = default }), Context));
        Assert.Throws<TypeGenerationManifestException>(() => codec.Encode(Contribution(Obj("Body", Prop("value", null!))), Context));
    }

    private static byte[] Bytes(JsonNode value) => Encoding.UTF8.GetBytes(value.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    private static TypeGenerationManifestException AssertProtocolFailure(byte[] bytes)
    {
        var error = Assert.Throws<TypeGenerationManifestException>(() => new TypeGenerationManifestCodec().DecodePayload(bytes));
        Assert.StartsWith("/", error.FieldPath);
        Assert.Equal("TG3001", error.Diagnostic.Code);
        return error;
    }

    private sealed record UnknownType : TypeDefinition;
}
