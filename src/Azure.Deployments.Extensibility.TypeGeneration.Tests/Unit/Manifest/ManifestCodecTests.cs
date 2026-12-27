// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Immutable;
using System.Globalization;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Azure.Deployments.Extensibility.TypeGeneration.Diagnostics;
using Azure.Deployments.Extensibility.TypeGeneration.Manifest;
using Azure.Deployments.Extensibility.TypeGeneration.Roslyn;
using Azure.Deployments.Extensibility.TypeGeneration.Semantics;
using Azure.Deployments.Extensibility.TypeGeneration.Tests.Support;
using Xunit;
using PropertyDefinition = Azure.Deployments.Extensibility.TypeGeneration.Semantics.PropertyDefinition;
using TypeDefinition = Azure.Deployments.Extensibility.TypeGeneration.Semantics.TypeDefinition;

namespace Azure.Deployments.Extensibility.TypeGeneration.Tests.Unit.Manifest;

[Trait("Category", "Unit")]
public partial class ManifestCodecTests
{
    private static readonly TypeGenerationProducerContext Context = new("1.0.0", new(
        Path.Combine(Path.GetTempPath(), "manifest-fixture", "Models.csproj"), "Models",
        "Models, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null", "net10.0", "Release", "AnyCPU", null,
        "sha256:" + new string('0', 64)));

    [Theory]
    [InlineData("Storage.Models", 5655, "1297bb62360c7f953b8873dfbae8e92f14425ef8d9696d8a4972933bbce8ede6")]
    [InlineData("Shared.Models", 1670, "0e58c6e5d831a1f1c966b1d0d8a43fd796cd65f38364b8624d7f91da5f28e067")]
    [InlineData("Utilities", 642, "8535db8437ee90bc1b1d12243a55c96b7a6f7a76a444f276f1638a740854a05d")]
    public void NormativeExamples_ReencodeToTheExactBytesAndDigest(string name, int length, string digest)
    {
        var bytes = Fixture(name);
        Assert.Equal(length, bytes.Length);
        Assert.Equal(digest, Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
        var codec = new TypeGenerationManifestCodec();
        var decoded = codec.DecodeForProduction(bytes, "1.0.0");
        var encoded = codec.EncodeForProduction(decoded.Contribution,
            new(decoded.Header.ProducerVersion, decoded.Header.Project), "1.0.0");

        Assert.Equal(bytes, encoded.Utf8Json.ToArray());
        Assert.Equal("sha256:" + digest, encoded.ContentHash);
        ManifestGraphAssert.Equivalent(decoded.Contribution, codec.DecodePayload(encoded.Utf8Json.AsMemory()).Contribution);
        if (name == "Storage.Models")
        {
            var body = Assert.IsType<ObjectTypeDefinition>(Assert.Single(decoded.Contribution.ResourceTypes).Body);
            Assert.Same(body, Assert.IsType<UnionTypeDefinition>(body.Properties[1].Type).Elements[0].Type);
            var configuration = Assert.IsType<ObjectTypeDefinition>(Assert.Single(decoded.Contribution.ConfigurationCandidates).Schema);
            Assert.Same(body.Properties[0].Type, body.Properties[2].Type);
            Assert.Same(body.Properties[0].Type, configuration.Properties[0].Type);
        }
        if (name == "Shared.Models")
        {
            Assert.Empty(decoded.Contribution.ResourceTypes);
            var candidate = Assert.Single(decoded.Contribution.ConfigurationCandidates);
            Assert.Null(candidate.Schema);
            Assert.Equal(TypeGenDiagnosticSeverity.Error, Assert.Single(candidate.Diagnostics).Severity);
            Assert.Single(decoded.Contribution.SourceProvenance.GetRelatedLocations(candidate.Diagnostics[0]));
        }
    }

    [Fact]
    public void AllKindsFieldsHistoryFunctionsAndProvenance_RoundTripWithoutProjection()
    {
        var contribution = FullGraph();
        var codec = new TypeGenerationManifestCodec();
        var encoded = codec.Encode(contribution, Context);
        var result = codec.DecodePayload(encoded.Utf8Json.AsMemory());
        ManifestGraphAssert.Equivalent(contribution, result.Contribution);
        var json = JsonNode.Parse(encoded.Utf8Json.AsSpan())!;
        Assert.Equal(10, json["typeNodes"]!.AsArray().Select(node => (string)node!["kind"]!).Distinct().Count());
        Assert.Equal("a", (string)json["typeNodes"]!.AsArray().Single(node => (string)node!["kind"]! == "discriminatedObject")!["cases"]![0]!["value"]!);
        Assert.Throws<TypeGenerationManifestException>(() => codec.DecodeForProduction(encoded.Utf8Json.AsMemory(), "1.0.0"));
        Assert.Throws<TypeGenerationManifestException>(() => codec.EncodeForProduction(contribution, Context, "1.0.0"));
    }

    [Fact]
    public void SameNamedCandidates_RetainSeparateOutcomesAndDeterministicOrdering()
    {
        var original = FullGraph();
        var valid = original.ConfigurationCandidates[0] with { DeclaringTypeName = "Same.Config" };
        var failed = original.ConfigurationCandidates[1] with { DeclaringTypeName = "Same.Config", SourceLocation = null };
        var contribution = original with { ConfigurationCandidates = [failed, valid] };
        var codec = new TypeGenerationManifestCodec();
        var encoded = codec.Encode(contribution, Context);
        var reordered = codec.Encode(contribution with { ConfigurationCandidates = [valid, failed] }, Context);

        Assert.Equal(encoded.Utf8Json.ToArray(), reordered.Utf8Json.ToArray());
        var decoded = codec.DecodePayload(encoded.Utf8Json.AsMemory()).Contribution;
        ManifestGraphAssert.Equivalent(contribution, decoded);
        Assert.Equal(2, decoded.ConfigurationCandidates.Length);
        Assert.Null(decoded.ConfigurationCandidates[0].Schema);
        Assert.NotNull(decoded.ConfigurationCandidates[1].Schema);
    }

    [Fact]
    public void SharedAndEqualButDistinctObjects_ArePreserved()
    {
        var shared = Obj("Same", Prop("value", new StringTypeDefinition()));
        var distinct = Obj("Same", Prop("value", new StringTypeDefinition()));
        var contribution = Contribution(Obj("Root", Prop("first", shared), Prop("again", shared), Prop("distinct", distinct)));
        var decoded = RoundTrip(contribution);
        var properties = Assert.IsType<ObjectTypeDefinition>(decoded.ResourceTypes[0].Body).Properties;
        Assert.Same(properties[0].Type, properties[1].Type);
        Assert.NotSame(properties[0].Type, properties[2].Type);
        ManifestGraphAssert.Equivalent(contribution, decoded);
    }

    [Fact]
    public void BijectionAssertion_RejectsMergedNodesAndChangedBackEdges()
    {
        var first = Obj("Equal");
        var second = Obj("Equal");
        var original = Contribution(Obj("Root", Prop("a", first), Prop("b", second)));
        var merged = Contribution(Obj("Root", Prop("a", first), Prop("b", first)));
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => ManifestGraphAssert.Equivalent(original, merged));
        var cycle = new ObjectTypeDefinition("Cycle", self => ([Prop("next", self)], null));
        var broken = Obj("Cycle", Prop("next", Obj("Cycle")));
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => ManifestGraphAssert.Equivalent(Contribution(cycle), Contribution(broken)));
    }

    [Fact]
    public void AllocateLinkSeal_PreservesMutualArrayUnionAndDiscriminatorCycles()
    {
        var a = new ObjectTypeDefinition("A");
        var b = new ObjectTypeDefinition("B");
        var array = new ArrayTypeDefinition(true);
        var union = new UnionTypeDefinition(true);
        var discriminated = new DiscriminatedObjectTypeDefinition("Choice", "kind");
        Assert.Throws<InvalidOperationException>(() => array.ItemType);
        Assert.Throws<InvalidOperationException>(() => a.Properties);
        array.CompleteGraph(array);
        union.CompleteGraph([new() { Type = a }, new() { Type = new NullTypeDefinition() }]);
        a.CompleteGraph([Prop("b", b), Prop("array", array), Prop("parent", union), Prop("choice", discriminated)], null);
        b.CompleteGraph([Prop("a", a)], null);
        discriminated.CompleteGraph([], ImmutableDictionary<string, ObjectTypeDefinition>.Empty.Add("back", b));
        Assert.Throws<InvalidOperationException>(() => array.CompleteGraph(new StringTypeDefinition()));
        var original = Contribution(a);
        ManifestGraphAssert.Equivalent(original, RoundTrip(original));
    }

    [Fact(Timeout = 30000)]
    public async Task TenThousandNodeCycle_UsesStackSafeTraversalAndMaterialization()
    {
        await Task.Run(() =>
        {
            var nodes = Enumerable.Range(0, 10000).Select(index => new ObjectTypeDefinition("N" + index.ToString(CultureInfo.InvariantCulture))).ToArray();
            for (var index = 0; index < nodes.Length; index++)
                nodes[index].CompleteGraph([Prop("next", nodes[(index + 1) % nodes.Length])], null);
            var contribution = Contribution(nodes[0]);
            ManifestGraphAssert.Equivalent(contribution, RoundTrip(contribution));
        });
    }

    [Fact]
    public void ResourceAndCaseInsertionOrderAndCulture_DoNotChangeBytes()
    {
        var cases = new DiscriminatedObjectTypeDefinition
        {
            Name = "Choice", Discriminator = "kind", BaseProperties = [],
            Cases = ImmutableDictionary<string, ObjectTypeDefinition>.Empty.Add("z", Obj("Z")).Add("a", Obj("A")),
        };
        var first = Resource("R", cases, ["v2", "v1"]);
        var second = Resource("R", Obj("Other"), ["v3"]);
        var codec = new TypeGenerationManifestCodec();
        var a = new TypeGenerationProjectContribution([first, second], [], TypeGenerationSourceProvenance.Empty);
        var b = a with { ResourceTypes = [second, first with { Body = cases with { Cases = cases.Cases.Reverse().ToImmutableDictionary(StringComparer.Ordinal) } }] };
        var expected = codec.Encode(a, Context);
        var old = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("tr-TR");
            Assert.Equal(expected.Utf8Json.ToArray(), codec.Encode(b, Context).Utf8Json.ToArray());
            Assert.Equal(expected.ContentHash, codec.Encode(a, Context).ContentHash);
        }
        finally { CultureInfo.CurrentCulture = old; }
    }

    [Theory]
    [InlineData("net10.0", "2a06157406b26ce7aca4c906d107b198b0b0b7c0165131e1c3fb1769457c030b")]
    [InlineData("netstandard2.0", "78a35e508e0779bb6f044e390614dd4124dad1f1cfc5187aca23e34da1900a3c")]
    public void BuildVariantKey_MatchesIndependentNormativeBytes(string tfm, string expected)
    {
        var properties = new[] { KeyValuePair.Create("targetFramework", tfm), KeyValuePair.Create("configuration", "Release") };
        Assert.Equal("sha256:" + expected, TypeGenerationManifestCodec.BuildVariantKey(properties));
        var bytes = Encoding.UTF8.GetBytes("[\n  {\n    \"name\": \"CONFIGURATION\",\n    \"value\": \"Release\"\n  },\n  {\n    \"name\": \"TARGETFRAMEWORK\",\n    \"value\": \"" + tfm + "\"\n  }\n]");
        Assert.Equal(expected, Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
        Assert.Equal(TypeGenerationManifestCodec.BuildVariantKey(properties), TypeGenerationManifestCodec.BuildVariantKey(properties.Reverse()));
        var changedValue = properties.Select(pair => pair.Key == "configuration" ? KeyValuePair.Create(pair.Key, "release") : pair);
        Assert.NotEqual(TypeGenerationManifestCodec.BuildVariantKey(properties), TypeGenerationManifestCodec.BuildVariantKey(changedValue));
        Assert.NotEqual(TypeGenerationManifestCodec.BuildVariantKey([]),
            TypeGenerationManifestCodec.BuildVariantKey([KeyValuePair.Create("EMPTY", "")]));
        Assert.Throws<TypeGenerationManifestException>(() => TypeGenerationManifestCodec.BuildVariantKey(
            [KeyValuePair.Create("x", "one"), KeyValuePair.Create("X", "two")]));
    }

    [Fact]
    public void GoldenCarrierAndReorderedPayload_AreBoundUsingOriginalBytes()
    {
        var carrier = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Manifests", "Utilities.carrier.txt"));
        var lines = carrier.Split('\n');
        var original = Convert.FromBase64String(string.Concat(lines.Skip(3).TakeWhile(line => !line.EndsWith(" END", StringComparison.Ordinal)).Select(line => line[3..])));
        Assert.Equal(Fixture("Utilities"), original);
        var hash = TypeGenerationManifestCodec.ContentHash(original);
        Assert.Contains(hash, lines[1]);
        var json = JsonNode.Parse(original)!.AsObject();
        var reordered = new JsonObject(json.Reverse().Select(pair => KeyValuePair.Create(pair.Key, pair.Value?.DeepClone())));
        var raw = Encoding.UTF8.GetBytes(reordered.ToJsonString());
        var actualHash = TypeGenerationManifestCodec.ContentHash(raw);
        Assert.NotEqual(hash, actualHash);
        Assert.Throws<TypeGenerationManifestException>(() => TypeGenerationManifestCodec.ValidateContentHash(raw, hash));
        TypeGenerationManifestCodec.ValidateContentHash(raw, actualHash);
        var decoded = new TypeGenerationManifestCodec().DecodePayload(raw);
        Assert.Equal("Utilities", decoded.Header.Project.AssemblyName);
        var compilation = RoslynCompilationFactory.Create($$"""
            [assembly: System.Reflection.AssemblyVersion("1.0.0.0")]
            [assembly: System.Reflection.AssemblyMetadata("Bicep.TypeGeneration.ManifestHash", "{{actualHash}}")]
            """).WithAssemblyName("Utilities");
        using var stream = new MemoryStream();
        Assert.True(compilation.Emit(stream).Success);
        stream.Position = 0;
        using var pe = new PEReader(stream);
        var metadata = pe.GetMetadataReader();
        Assert.NotEqual(Guid.Empty, metadata.GetGuid(metadata.GetModuleDefinition().Mvid));
        var markers = new List<string?>();
        foreach (var handle in metadata.GetAssemblyDefinition().GetCustomAttributes())
        {
            var attribute = metadata.GetCustomAttribute(handle);
            if (attribute.Constructor.Kind != HandleKind.MemberReference) continue;
            var constructor = metadata.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
            if (constructor.Parent.Kind != HandleKind.TypeReference) continue;
            var type = metadata.GetTypeReference((TypeReferenceHandle)constructor.Parent);
            if (metadata.GetString(type.Namespace) != "System.Reflection" || metadata.GetString(type.Name) != "AssemblyMetadataAttribute") continue;
            var blob = metadata.GetBlobReader(attribute.Value);
            Assert.Equal(1, blob.ReadUInt16());
            if (blob.ReadSerializedString() == "Bicep.TypeGeneration.ManifestHash") markers.Add(blob.ReadSerializedString());
        }
        Assert.Equal(actualHash, Assert.Single(markers));
    }

    [Fact]
    public async Task ConcurrentCodecs_KeepNodeAndSourceIdentitiesIndependent()
    {
        var bytes = Fixture("Storage.Models");
        var codec = new TypeGenerationManifestCodec();
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            var decoded = codec.DecodePayload(bytes);
            Assert.Equal(bytes, codec.Encode(decoded.Contribution, new(decoded.Header.ProducerVersion, decoded.Header.Project)).Utf8Json.ToArray());
            return decoded.Contribution;
        })));
        for (var index = 1; index < results.Length; index++)
        {
            Assert.NotSame(results[0].ResourceTypes[0].Body, results[index].ResourceTypes[0].Body);
            Assert.NotSame(results[0].ResourceTypes[0].SourceLocation, results[index].ResourceTypes[0].SourceLocation);
            ManifestGraphAssert.Equivalent(results[0], results[index]);
        }
    }

    [Fact]
    public void RealFrontendContribution_RoundTripsAndFailedCandidatesAddNoSchema()
    {
        var source = """
            using Azure.Deployments.Extensibility.TypeGeneration.Attributes;
            [ResourceType("R")] public class R { public R? Parent { get; set; } }
            [BicepConfiguration] public class Bad { public double Value { get; set; } }
            """;
        var result = new TypeGenerationFrontend().ExtractContribution(RoslynCompilationFactory.Create(source, "same.cs"));
        Assert.NotNull(result.Contribution);
        var decoded = RoundTrip(result.Contribution);
        ManifestGraphAssert.Equivalent(result.Contribution, decoded);
        Assert.Null(Assert.Single(decoded.ConfigurationCandidates).Schema);
        var text = Encoding.UTF8.GetString(new TypeGenerationManifestCodec().Encode(result.Contribution, Context).Utf8Json.AsSpan());
        Assert.DoesNotContain("\"name\": \"Bad\"", text);
        Assert.Contains("\"declaringTypeName\": \"Bad\"", text);
    }

    [Fact]
    public void NullBoundsAndNullVersusEmptyDescriptions_AreNotDefaulted()
    {
        var contribution = Contribution(Obj("Body",
            Prop("unbounded", new IntegerTypeDefinition()),
            Prop("minOnly", new IntegerTypeDefinition { MinValue = long.MinValue }) with { Description = "" },
            Prop("maxOnly", new IntegerTypeDefinition { MaxValue = long.MaxValue }) with { Description = null }));
        ManifestGraphAssert.Equivalent(contribution, RoundTrip(contribution));
    }

    [Fact]
    public void TimelineProjection_DoesNotValidateInactiveSubgraphsAsActiveSchemas()
    {
        var later = new UnionTypeDefinition
        {
            Elements = [new() { Type = new StringLiteralTypeDefinition { Value = "later" }, Availability = new() { AddedAt = "v2" } }],
        };
        var property = Prop("later", later) with { Versioning = new() { Availability = new() { AddedAt = "v2" } } };
        var valid = Contribution(Obj("Body", property));
        ManifestGraphAssert.Equivalent(valid, RoundTrip(valid));
        var invalid = Contribution(Obj("Body", property with { Versioning = new() }));
        Assert.Throws<TypeGenerationManifestException>(() => new TypeGenerationManifestCodec().Encode(invalid, Context));
    }

    private static byte[] Fixture(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Manifests", name + ".json"));
    private static ObjectTypeDefinition Obj(string name, params PropertyDefinition[] properties) => new() { Name = name, Properties = properties.ToImmutableArray() };
    private static PropertyDefinition Prop(string name, TypeDefinition type) => new() { Name = name, Type = type };
    private static ResourceTypeDefinition Resource(string name, TypeDefinition body, ImmutableArray<string> versions) => new()
    {
        Name = name, Body = body, ApiVersions = versions, ReadableScopes = ResourceScope.All, WritableScopes = ResourceScope.All, ResourceFunctions = [],
    };
    private static TypeGenerationProjectContribution Contribution(TypeDefinition body) =>
        new([Resource("R", body, ["v1", "v2"])], [], TypeGenerationSourceProvenance.Empty);
    private static TypeGenerationProjectContribution RoundTrip(TypeGenerationProjectContribution contribution)
    {
        var codec = new TypeGenerationManifestCodec();
        return codec.DecodePayload(codec.Encode(contribution, Context).Utf8Json.AsMemory()).Contribution;
    }

    private static TypeGenerationProjectContribution FullGraph()
    {
        var location = new SourceLocation { FilePath = "same.cs", Start = 10, Length = 2 };
        var other = location with { };
        var file = new TypeGenerationSourceFile("same.cs", new("sha256", new string('a', 64)));
        var second = new TypeGenerationSourceFile("same.cs", new("sha1", new string('b', 40)));
        var entries = ImmutableDictionary.CreateBuilder<SourceLocation, TypeGenerationSourceEntry>(ReferenceEqualityComparer.Instance);
        entries.Add(location, new(file, new("same.cs", 1, 11, 1, 13), new("virtual.cs", 50, 2, 50, 4)));
        entries.Add(other, new(second, new("same.cs", 1, 11, 1, 13), null));
        var warning = new TypeGenDiagnostic("TG1505", TypeGenDiagnosticSeverity.Warning, "Warning retained.", location);
        var hidden = new TypeGenDiagnostic("TG1601", TypeGenDiagnosticSeverity.Hidden, "Hidden retained.", other);
        var failed = new TypeGenDiagnostic("TG1501", TypeGenDiagnosticSeverity.Error, "Deferred failure retained.", other);
        var related = ImmutableDictionary.CreateBuilder<TypeGenDiagnostic, ImmutableArray<SourceLocation>>(ReferenceEqualityComparer.Instance);
        related.Add(failed, [location]);
        var text = new StringTypeDefinition { Sensitive = true, MinLength = 1, MaxLength = long.MaxValue, Pattern = "é<>&\n\U0001F9EA", SourceLocation = location };
        var history = Obj("HistoryOnly", Prop("past", new BooleanTypeDefinition()));
        var integer = new IntegerTypeDefinition { MinValue = long.MinValue, MaxValue = long.MaxValue };
        var versioning = new PropertyVersioning
        {
            Availability = new() { AddedAt = "late", RemovedAt = "final" },
            NameChangedFrom = new() { AtVersion = "early", PreviousValue = "previous" },
            TypeChangedFrom = new() { AtVersion = "early", PreviousValue = history },
            RequiredChangedFrom = new() { AtVersion = "early", PreviousValue = false },
        };
        var choice = new DiscriminatedObjectTypeDefinition
        {
            Name = "Choice", Discriminator = "kind", BaseProperties = [Prop("base", text)],
            Cases = ImmutableDictionary<string, ObjectTypeDefinition>.Empty.Add("b", Obj("CaseB")).Add("a", Obj("CaseA")), SourceLocation = other,
        };
        var union = new UnionTypeDefinition
        {
            Elements = [
                new() { Type = new StringLiteralTypeDefinition { Value = "red" }, Availability = new() { RemovedAt = "final" }, SourceLocation = location },
                new() { Type = new StringLiteralTypeDefinition { Value = "blue" }, Availability = new() { AddedAt = "early" }, SourceLocation = other }],
        };
        var body = Obj("Body",
            Prop("any", new AnyTypeDefinition()), Prop("null", new NullTypeDefinition()),
            Prop("integer", integer) with { Flags = (PropertyFlags)31, Description = "", Versioning = versioning, SourceLocation = location },
            Prop("string", text), Prop("literal", new StringLiteralTypeDefinition { Value = "" }),
            Prop("array", new ArrayTypeDefinition { ItemType = text, MinLength = 0, MaxLength = 8 }),
            Prop("map", Obj("Map") with { AdditionalProperties = text, Sensitive = true }),
            Prop("choice", choice), Prop("union", union)) with { SourceLocation = other };
        var resource = Resource("R", body, ["late", "early", "final"]) with
        {
            ReadableScopes = ResourceScope.Subscription, WritableScopes = ResourceScope.None, SourceLocation = location,
            ResourceFunctions = [
                new() { Name = "first", InputType = null, OutputType = text, Description = "", Availability = new() { AddedAt = "early" }, SourceLocation = other },
                new() { Name = "second", InputType = history, OutputType = integer, Description = null, SourceLocation = location }],
        };
        return new([resource],
            [new("A.Valid", location, Obj("Config", Prop("text", text)), [warning, hidden]), new("Z.Failed", other, null, [failed])],
            new(entries.ToImmutable(), related.ToImmutable()));
    }
}
