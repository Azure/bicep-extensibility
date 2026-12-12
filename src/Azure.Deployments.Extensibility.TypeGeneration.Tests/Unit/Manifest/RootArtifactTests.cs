// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Immutable;
using System.Text;
using System.Text.Json.Nodes;
using System.Reflection;
using Azure.Deployments.Extensibility.TypeGeneration;
using Azure.Deployments.Extensibility.TypeGeneration.Manifest;
using Azure.Deployments.Extensibility.TypeGeneration.Semantics;
using Azure.Deployments.Extensibility.TypeGeneration.Tests.Support;
using Bicep.TypeGeneration.MSBuild.Aggregation;
using Bicep.TypeGeneration.MSBuild.Artifacts;
using Bicep.TypeGeneration.MSBuild.Publication;
using Xunit;
using static Azure.Deployments.Extensibility.TypeGeneration.Tests.Support.RootArtifactFixture;

namespace Azure.Deployments.Extensibility.TypeGeneration.Tests.Unit.Manifest;

[Trait("Category", "Unit")]
public class RootArtifactTests
{
    [Fact]
    public async Task HostWarningEscalation_StopsBeforeBackendAndPublication()
    {
        using var fixture = new RootArtifactFixture();
        var warning = new Azure.Deployments.Extensibility.TypeGeneration.Diagnostics.TypeGenDiagnostic("TG1505",
            Azure.Deployments.Extensibility.TypeGeneration.Diagnostics.TypeGenDiagnosticSeverity.Warning, "Deferred warning.", null);
        var contribution = Contribution() with { ConfigurationCandidates = [new("Configuration", null, Object("Configuration"), [warning])] };
        var root = fixture.Emit("Root", contribution);
        var request = new RootPackageGenerationRequest(root.BuildInstance, new(root, [root]), ProducerVersion, false,
            new("Example", "1"), Output(root), true);
        var failed = await new RootPackageGenerationService(backend: (_, _) => throw new InvalidOperationException("Escalated warning reached backend."),
            warningsAsErrors: code => code == "TG1505").GenerateAsync(request);
        Assert.False(failed.Succeeded);
        Assert.Null(failed.PackagePath);
        Assert.False(File.Exists(request.Output.Destination));
        Assert.Equal("TG1505", Assert.Single(failed.Diagnostics).Diagnostic.Code);
        Assert.True((await new RootPackageGenerationService().GenerateAsync(request)).Succeeded);
    }

    [Fact]
    public async Task ItemCodec_PreservesEscapingAndRejectsBadFieldsInAnIsolatedHost()
    {
        using var fixture = new RootArtifactFixture();
        var configuration = typeof(RootArtifactTests).Assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()!.Configuration;
        var helper = Path.Combine(RealProjectFixture.RepositoryRoot, "src", "Azure.Deployments.Extensibility.TypeGeneration.Tests",
            "Fixtures", "BuildPackage", "BuildLogInspector", "bin", configuration, "net10.0", "BuildLogInspector.dll");
        var result = await RealProjectFixture.RunProcessAsync(fixture.DirectoryPath, [helper, "descriptor-check", fixture.DirectoryPath]);
        Assert.True(result.ExitCode == 0, result.Output + result.Error);
    }

    [Theory]
    [InlineData("missing-root")]
    [InlineData("wrong-root")]
    [InlineData("root-only-extra")]
    [InlineData("hash-conflict")]
    [InlineData("mvid-conflict")]
    [InlineData("path-conflict")]
    [InlineData("shared-owned-path")]
    [InlineData("unsupported-tfm")]
    [InlineData("protocol")]
    [InlineData("producer-version")]
    [InlineData("missing-authorization")]
    public async Task SelectionErrors_FailBeforeReadingAnyPayload(string scenario)
    {
        using var fixture = new RootArtifactFixture();
        var root = fixture.Emit("Root", Contribution());
        var child = fixture.Emit("Child", Contribution());
        var current = root.BuildInstance;
        var explicitRoot = root;
        var include = true;
        ImmutableArray<ManifestArtifactDescriptor> all = [root, child];
        switch (scenario)
        {
            case "missing-root": all = [child]; break;
            case "wrong-root": current = child.BuildInstance; break;
            case "root-only-extra": include = false; break;
            case "hash-conflict": all = [root, root with { ManifestContentHash = "sha256:" + new string('a', 64) }]; break;
            case "mvid-conflict": all = [root, root with { AssemblyMvid = Guid.NewGuid() }]; break;
            case "path-conflict": all = [root, root with { CarrierPath = Path.Combine(fixture.DirectoryPath, "Other.g.cs") }]; break;
            case "shared-owned-path": all = [root, child with { PendingMarkerPath = root.PendingMarkerPath }]; break;
            case "unsupported-tfm": all = [root, child with { BuildInstance = child.BuildInstance with { TargetFramework = "net9.0" } }]; break;
            case "protocol": all = [root, child with { ProtocolVersion = 2 }]; break;
            case "producer-version": all = [root, child with { ProducerVersion = "2.0.0" }]; break;
        }
        var reads = 0;
        var service = new RootPackageGenerationService(new(path => { reads++; return File.OpenRead(path); }));
        var result = await service.GenerateAsync(new(current, new(explicitRoot, all), ProducerVersion, include,
            new("Example", "1.0"), Output(root), scenario != "missing-authorization"));
        Assert.False(result.Succeeded);
        Assert.Null(result.PackagePath);
        Assert.Equal(0, reads);
        Assert.NotEmpty(result.Diagnostics);
    }

    [Fact]
    public async Task DuplicateDiscovery_DecodesOnceAndIndependentGraphsStayIndependent()
    {
        using var fixture = new RootArtifactFixture();
        var recursive = new ObjectTypeDefinition("Node", self => ([Property("next", new UnionTypeDefinition
        { Elements = [new() { Type = self }, new() { Type = new NullTypeDefinition() }] })], null));
        var root = fixture.Emit("Root", Contribution(Resource("First", body: recursive)));
        var child = fixture.Emit("Child", Contribution(Resource("Second", body: recursive)), "netstandard2.0");
        var reads = new Dictionary<string, int>(StringComparer.Ordinal);
        var reader = new RootContributionArtifactReader(path =>
        {
            reads[path] = reads.GetValueOrDefault(path) + 1;
            return File.OpenRead(path);
        });
        var service = new RootPackageGenerationService(reader, backend: (model, _) =>
        {
            Assert.NotSame(model.ResourceTypes[0].Body, model.ResourceTypes[1].Body);
            foreach (var resource in model.ResourceTypes)
            {
                var body = Assert.IsType<ObjectTypeDefinition>(resource.Body);
                Assert.Same(body, Assert.IsType<UnionTypeDefinition>(body.Properties[0].Type).Elements[0].Type);
            }
            return new Azure.Deployments.Extensibility.TypeGeneration.Backend.TypeGenerationPackageGenerator().Generate(model);
        });
        var result = await service.GenerateAsync(new(root.BuildInstance, new(root, [child, root, child, root]), ProducerVersion, true,
            new("Example", "1.0"), Output(root), true));
        Assert.True(result.Succeeded, string.Join("\n", result.Diagnostics.Select(value => value.Diagnostic.Message)));
        Assert.Equal(4, reads.Count);
        Assert.All(reads.Values, count => Assert.Equal(1, count));
    }

    [Theory]
    [InlineData("carrier-hash")]
    [InlineData("descriptor-hash")]
    [InlineData("descriptor-mvid")]
    [InlineData("replacement-pair")]
    [InlineData("same-hash-new-mvid")]
    [InlineData("malformed-carrier")]
    [InlineData("missing-carrier")]
    [InlineData("missing-dll")]
    [InlineData("missing-stamp")]
    [InlineData("pending")]
    [InlineData("header-context")]
    [InlineData("assembly-identity")]
    public async Task RootRevalidation_RejectsEachChangedBindingWithoutRepair(string scenario)
    {
        using var fixture = new RootArtifactFixture();
        var root = fixture.Emit("Root", Contribution(Resource("R")));
        var original = root;
        switch (scenario)
        {
            case "carrier-hash": File.WriteAllText(root.CarrierPath, File.ReadAllText(root.CarrierPath).Replace(root.ManifestContentHash, "sha256:" + new string('a', 64), StringComparison.Ordinal)); break;
            case "descriptor-hash": root = root with { ManifestContentHash = "sha256:" + new string('a', 64) }; break;
            case "descriptor-mvid": root = root with { AssemblyMvid = Guid.NewGuid() }; break;
            case "replacement-pair": _ = fixture.Emit("Root", Contribution(Resource("Changed"))); break;
            case "same-hash-new-mvid":
                var changed = fixture.Emit("Root", Contribution(Resource("R")), method: "2");
                Assert.Equal(original.ManifestContentHash, changed.ManifestContentHash);
                Assert.NotEqual(original.AssemblyMvid, changed.AssemblyMvid);
                break;
            case "malformed-carrier": File.AppendAllText(root.CarrierPath, "// extra"); break;
            case "missing-carrier": File.Delete(root.CarrierPath); break;
            case "missing-dll": File.Delete(root.ImplementationAssemblyPath); break;
            case "missing-stamp": File.Delete(root.ProducerContextPath); break;
            case "pending": File.WriteAllText(root.PendingMarkerPath, "incomplete"); break;
            case "header-context": root = root with { BuildInstance = root.BuildInstance with { Configuration = "Debug" } }; break;
            case "assembly-identity": root = root with { AssemblyIdentity = "Root, Version=9.0.0.0, Culture=neutral, PublicKeyToken=null" }; break;
        }
        var paths = root.OwnedPaths.Where(File.Exists).ToArray();
        var before = paths.Select(path => (File.ReadAllBytes(path), File.GetLastWriteTimeUtc(path))).ToArray();
        var service = new RootPackageGenerationService(backend: (_, _) => throw new InvalidOperationException("Backend must not run."));
        var result = await service.GenerateAsync(new(root.BuildInstance, new(root, [root]), ProducerVersion, false,
            new("Example", "1"), Output(root), true));
        Assert.False(result.Succeeded);
        Assert.Null(result.PackagePath);
        for (var index = 0; index < paths.Length; index++)
        {
            Assert.Equal(before[index].Item1, File.ReadAllBytes(paths[index]));
            Assert.Equal(before[index].Item2, File.GetLastWriteTimeUtc(paths[index]));
        }
    }

    [Fact]
    public async Task GlobalFailureThenValidPublication_DoesNotAdoptAnUnownedDestination()
    {
        using var fixture = new RootArtifactFixture();
        var root = fixture.Emit("Root", Contribution(Resource("R", ["v"])));
        var child = fixture.Emit("Child", Contribution(Resource("R", ["v"])));
        var destination = Path.Combine(fixture.DirectoryPath, "unowned.tgz");
        File.WriteAllBytes(destination, [1, 2, 3]);
        var time = File.GetLastWriteTimeUtc(destination);
        var request = new RootPackageGenerationRequest(root.BuildInstance, new(root, [root, child]), ProducerVersion, true,
            new("Example", "1"), Output(root, destination), true);
        var service = new RootPackageGenerationService();
        var conflict = await service.GenerateAsync(request);
        Assert.Contains(conflict.Diagnostics, value => value.Diagnostic.Code == Azure.Deployments.Extensibility.TypeGeneration.Diagnostics.TypeGenDiagnosticCodes.DuplicateResourceName);
        var changed = fixture.Emit("Child", Contribution(Resource("Other")));
        var ownership = await service.GenerateAsync(request with { Artifacts = new(root, [root, changed]) });
        Assert.Contains(ownership.Diagnostics, value => value.Diagnostic.Code == Azure.Deployments.Extensibility.TypeGeneration.Diagnostics.TypeGenDiagnosticCodes.PackageOwnership);
        Assert.Null(ownership.PackagePath);
        Assert.False(File.Exists(Slot(root).ReceiptPath));
        Assert.Throws<PackageOwnershipException>(() => PackageOwnership.Clean(Slot(root), destination, []));
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(destination));
        Assert.Equal(time, File.GetLastWriteTimeUtc(destination));
    }

    [Fact]
    public async Task ProductionProfileAndHeaderFields_AreCheckedAfterConsistentBinding()
    {
        using var fixture = new RootArtifactFixture();
        foreach (var field in new[] { "projectPath", "targetFramework", "configuration", "platform", "runtimeIdentifier", "buildVariantKey",
            "assemblyName", "assemblyIdentity", "producerVersion", "protocolVersion", "profile", "ignored-candidate" })
        {
            var contribution = Contribution(Resource("R"));
            if (field == "ignored-candidate")
            {
                contribution = contribution with { ConfigurationCandidates = [new("Config", null, Object("Config"), [])] };
            }
            var root = fixture.Emit("Producer" + field.Replace("-", "", StringComparison.Ordinal), contribution, transform: bytes =>
            {
                var json = JsonNode.Parse(bytes)!;
                var project = json["header"]!["project"]!;
                switch (field)
                {
                    case "projectPath": project[field] = Path.Combine(fixture.DirectoryPath, "Other.csproj"); break;
                    case "targetFramework": project[field] = "net9.0"; break;
                    case "configuration": project[field] = "Debug"; break;
                    case "platform": project[field] = "x64"; break;
                    case "runtimeIdentifier": project[field] = "win-x64"; break;
                    case "buildVariantKey": project[field] = "sha256:" + new string('a', 64); break;
                    case "assemblyName": project[field] = "Other"; project["assemblyIdentity"] = "Other, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null"; break;
                    case "assemblyIdentity": project[field] = ((string)project[field]!).Replace("Version=0.0.0.0", "Version=9.0.0.0", StringComparison.Ordinal); break;
                    case "producerVersion": json["header"]![field] = "9.0.0"; break;
                    case "protocolVersion": json["header"]![field] = 2; break;
                    case "profile": json["resources"]![0]!["readableScopes"] = 0; break;
                    case "ignored-candidate": json["configurationCandidates"]![0]!["schemaTypeId"] = 9999; break;
                }
                return Encoding.UTF8.GetBytes(json.ToJsonString());
            });
            var service = new RootPackageGenerationService(backend: (_, _) => throw new InvalidOperationException("Backend must not run."));
            var selected = root;
            ImmutableArray<ManifestArtifactDescriptor> descriptors = [root];
            if (field == "ignored-candidate")
            {
                selected = fixture.Emit("ActualRoot", Contribution());
                descriptors = [selected, root];
            }
            var result = await service.GenerateAsync(new(selected.BuildInstance, new(selected, descriptors), ProducerVersion, true,
                new("Example", "1"), Output(selected), true));
            Assert.False(result.Succeeded);
            Assert.NotEmpty(result.Diagnostics);
            if (field is not ("profile" or "ignored-candidate"))
            {
                Assert.Contains(result.Diagnostics, value => value.Diagnostic.Message.Contains(field, StringComparison.OrdinalIgnoreCase));
            }
        }
    }

    [Theory]
    [InlineData("project")]
    [InlineData("carrier")]
    [InlineData("dll")]
    [InlineData("stamp")]
    [InlineData("pending")]
    [InlineData("child-default")]
    [InlineData("child-receipt")]
    [InlineData("own-receipt")]
    public async Task OutputProtection_IncludesEverySelectedProducerAndReservedMissingSlot(string role)
    {
        using var fixture = new RootArtifactFixture();
        var root = fixture.Emit("Root", Contribution());
        var child = fixture.Emit("Child", Contribution());
        var childSlot = Slot(child);
        var target = role switch
        {
            "project" => child.BuildInstance.ProjectPath,
            "carrier" => child.CarrierPath,
            "dll" => child.ImplementationAssemblyPath,
            "stamp" => child.ProducerContextPath,
            "pending" => child.PendingMarkerPath,
            "child-default" => childSlot.DefaultPackagePath,
            "child-receipt" => childSlot.ReceiptPath,
            _ => Slot(root).ReceiptPath,
        };
        var existed = File.Exists(target);
        var bytes = existed ? File.ReadAllBytes(target) : null;
        var service = new RootPackageGenerationService(reader: new(_ => throw new InvalidOperationException("Unsafe output must fail before reading payloads.")));
        var result = await service.GenerateAsync(new(root.BuildInstance, new(root, [root, child]), ProducerVersion, true,
            new("Example", "1"), Output(root, target), true));
        Assert.False(result.Succeeded);
        Assert.Equal(existed, File.Exists(target));
        if (existed) { Assert.Equal(bytes, File.ReadAllBytes(target)); }
    }

    [Fact]
    public void Reader_UsesOnePayloadBufferAndIgnoresLegacyEnvelopes()
    {
        using var fixture = new RootArtifactFixture();
        var root = fixture.Emit("Root", Contribution(Resource("Original")));
        var bytes = File.ReadAllBytes(root.CarrierPath);
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(root.ProducerContextPath)!, "contribution.json"), "{not an envelope}");
        var carrierReads = 0;
        var reader = new RootContributionArtifactReader(path =>
        {
            if (path == root.CarrierPath)
            {
                carrierReads++;
                File.WriteAllText(path, "// changed after the captured read");
                return new MemoryStream(bytes, writable: false);
            }
            return File.OpenRead(path);
        });
        var verified = reader.ReadVerified(root, ProducerVersion);
        Assert.Equal("Original", Assert.Single(verified.Decoded.Contribution.ResourceTypes).Name);
        Assert.Equal(1, carrierReads);
        var localReads = 0;
        File.WriteAllBytes(root.CarrierPath, bytes);
        _ = ContributionArtifactVerifier.Read(root.Context, root.CarrierPath, root.ImplementationAssemblyPath, ProducerVersion, default,
            open: path =>
            {
                if (path == root.CarrierPath) { localReads++; return new MemoryStream(bytes, writable: false); }
                return File.OpenRead(path);
            });
        Assert.Equal(1, localReads);
        File.WriteAllText(root.CarrierPath, "// changed after local verification");
        Assert.Throws<Azure.Deployments.Extensibility.TypeGeneration.Manifest.TypeGenerationManifestException>(
            () => new RootContributionArtifactReader().ReadVerified(root, ProducerVersion));
    }
}
