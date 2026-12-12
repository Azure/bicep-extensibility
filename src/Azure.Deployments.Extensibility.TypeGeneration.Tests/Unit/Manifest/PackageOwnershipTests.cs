// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Immutable;
using System.IO.Compression;
using System.Formats.Tar;
using System.Text;
using System.Text.Json.Nodes;
using Azure.Deployments.Extensibility.TypeGeneration.Backend;
using Azure.Deployments.Extensibility.TypeGeneration.Backend.Packaging;
using Azure.Deployments.Extensibility.TypeGeneration.Semantics;
using Azure.Deployments.Extensibility.TypeGeneration.Tests.Support;
using System.Reflection;
using Bicep.TypeGeneration.MSBuild.Publication;
using Xunit;
using static Azure.Deployments.Extensibility.TypeGeneration.Tests.Support.RootArtifactFixture;

namespace Azure.Deployments.Extensibility.TypeGeneration.Tests.Unit.Manifest;

[Trait("Category", "Unit")]
public class PackageOwnershipTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NonDefaultPublication_RequiresBothCommitsAndPreservesBothReuseTimestamps(bool inside)
    {
        using var fixture = new Fixture(inside);
        var stages = new List<PackagePublicationStage>();
        var publisher = new RootPackagePublisher(stages.Add);
        var first = await publisher.PublishAsync(fixture.Request, Package());
        Assert.True(first.Changed);
        Assert.True(stages.IndexOf(PackagePublicationStage.ReceiptStaged) < stages.IndexOf(PackagePublicationStage.ArchiveCommitted));
        Assert.True(stages.IndexOf(PackagePublicationStage.ArchiveCommitted) < stages.IndexOf(PackagePublicationStage.ReceiptCommitted));
        var receipt = PackageOwnershipReceipt.Decode(File.ReadAllBytes(fixture.Slot.ReceiptPath));
        Assert.True(receipt.Matches(fixture.Slot, fixture.Destination));
        Assert.Equal(PackageOwnership.Digest(File.ReadAllBytes(fixture.Destination)), receipt.ArchiveSha256);
        var before = Snapshot(fixture.Destination, fixture.Slot.ReceiptPath);
        var same = await publisher.PublishAsync(fixture.Request, Package());
        Assert.False(same.Changed);
        AssertSnapshot(before, fixture.Destination, fixture.Slot.ReceiptPath);
        var changed = await publisher.PublishAsync(fixture.Request, Package("2"));
        Assert.True(changed.Changed);
        PackageOwnership.Clean(fixture.Slot with { }, fixture.Destination, [], default);
        Assert.False(File.Exists(fixture.Destination));
        Assert.False(File.Exists(fixture.Slot.ReceiptPath));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task UnownedNonDefaultFiles_AreNeverAdoptedOrDeleted(bool inside, bool validArchive)
    {
        using var fixture = new Fixture(inside);
        Directory.CreateDirectory(Path.GetDirectoryName(fixture.Destination)!);
        File.WriteAllBytes(fixture.Destination, validArchive ? Package().ArchiveBytes.ToArray() : [1, 2, 3]);
        var before = Snapshot(fixture.Destination);
        await Assert.ThrowsAsync<PackageOwnershipException>(() => new RootPackagePublisher().PublishAsync(fixture.Request, Package()));
        Directory.CreateDirectory(fixture.Slot.StateDirectory);
        File.WriteAllBytes(fixture.Slot.DefaultPackagePath, [9]);
        Assert.Throws<PackageOwnershipException>(() => PackageOwnership.Clean(fixture.Slot, fixture.Destination, []));
        Assert.True(File.Exists(fixture.Slot.DefaultPackagePath));
        Assert.False(File.Exists(fixture.Slot.ReceiptPath));
        AssertSnapshot(before, fixture.Destination);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("unknown")]
    [InlineData("duplicate")]
    [InlineData("version")]
    [InlineData("fraction-version")]
    [InlineData("project")]
    [InlineData("framework")]
    [InlineData("intermediate")]
    [InlineData("destination")]
    [InlineData("relative")]
    [InlineData("digest")]
    [InlineData("uppercase-digest")]
    [InlineData("null")]
    [InlineData("bom")]
    [InlineData("corrupt-archive")]
    [InlineData("changed-valid-archive")]
    public async Task BrokenReceiptsOrArchiveBytes_RejectReplaceReuseAndClean(string fault)
    {
        using var fixture = new Fixture();
        await new RootPackagePublisher().PublishAsync(fixture.Request, Package());
        var node = JsonNode.Parse(File.ReadAllBytes(fixture.Slot.ReceiptPath))!.AsObject();
        switch (fault)
        {
            case "missing": node.Remove("archiveSha256"); break;
            case "unknown": node["other"] = 1; break;
            case "version": node["version"] = 2; break;
            case "fraction-version": node["version"] = 1.5; break;
            case "project": node["projectPath"] = Path.Combine(fixture.Root, "Other.csproj"); break;
            case "framework": node["targetFramework"] = "netstandard2.0"; break;
            case "intermediate": node["intermediateDirectory"] = Path.Combine(fixture.Root, "other-obj"); break;
            case "destination": node["packagePath"] = Path.Combine(fixture.Root, "historical.tgz"); break;
            case "relative": node["packagePath"] = "relative.tgz"; break;
            case "digest": node["archiveSha256"] = new string('a', 64); break;
            case "uppercase-digest": node["archiveSha256"] = ((string)node["archiveSha256"]!).ToUpperInvariant(); break;
            case "null": node["projectPath"] = null; break;
            case "corrupt-archive": File.WriteAllBytes(fixture.Destination, [1, 2, 3]); break;
            case "changed-valid-archive": File.WriteAllBytes(fixture.Destination, Package("different").ArchiveBytes.ToArray()); break;
        }
        var text = node.ToJsonString();
        if (fault == "duplicate") { text = "{\"version\":1," + text[1..]; }
        var bytes = Encoding.UTF8.GetBytes(text);
        if (fault == "bom") { bytes = [0xef, 0xbb, 0xbf, .. bytes]; }
        File.WriteAllBytes(fixture.Slot.ReceiptPath, bytes);
        var before = Snapshot(fixture.Destination, fixture.Slot.ReceiptPath);
        await Assert.ThrowsAsync<PackageOwnershipException>(() => new RootPackagePublisher().PublishAsync(fixture.Request, Package()));
        Assert.Throws<PackageOwnershipException>(() => PackageOwnership.Clean(fixture.Slot, fixture.Destination, []));
        AssertSnapshot(before, fixture.Destination, fixture.Slot.ReceiptPath);
    }

    [Theory]
    [InlineData(false, "BeforeReceiptStage")]
    [InlineData(false, "ReceiptStaged")]
    [InlineData(false, "BeforeArchiveCommit")]
    [InlineData(false, "ArchiveCommitted")]
    [InlineData(false, "BeforeReceiptCommit")]
    [InlineData(true, "BeforeReceiptStage")]
    [InlineData(true, "ReceiptStaged")]
    [InlineData(true, "BeforeArchiveCommit")]
    [InlineData(true, "ArchiveCommitted")]
    [InlineData(true, "BeforeReceiptCommit")]
    public async Task TwoCommitFailures_PreserveTheCorrectBoundaryAndNeverSynthesizeOwnership(bool existing, string phase)
    {
        using var fixture = new Fixture();
        if (existing) { await new RootPackagePublisher().PublishAsync(fixture.Request, Package("old")); }
        var previous = existing ? Snapshot(fixture.Destination, fixture.Slot.ReceiptPath) : [];
        var stage = Enum.Parse<PackagePublicationStage>(phase);
        var candidate = Package("new");
        var publisher = new RootPackagePublisher(point => { if (point == stage) { throw new IOException("Injected " + phase); } });
        var error = await Assert.ThrowsAsync<PackagePublicationException>(() => publisher.PublishAsync(fixture.Request, candidate));
        var committed = stage >= PackagePublicationStage.ArchiveCommitted;
        Assert.Equal(committed, error.ArchiveCommitted);
        if (committed)
        {
            Assert.Equal(candidate.ArchiveBytes.ToArray(), File.ReadAllBytes(fixture.Destination));
            if (existing) { Assert.Equal(previous[1].Bytes, File.ReadAllBytes(fixture.Slot.ReceiptPath)); }
            else { Assert.False(File.Exists(fixture.Slot.ReceiptPath)); }
            await Assert.ThrowsAsync<PackageOwnershipException>(() => new RootPackagePublisher().PublishAsync(fixture.Request, candidate));
            Assert.Throws<PackageOwnershipException>(() => PackageOwnership.Clean(fixture.Slot, fixture.Destination, []));
            File.Delete(fixture.Destination);
            Assert.True((await new RootPackagePublisher().PublishAsync(fixture.Request, candidate)).Changed);
        }
        else if (existing) { AssertSnapshot(previous, fixture.Destination, fixture.Slot.ReceiptPath); }
        else
        {
            Assert.False(File.Exists(fixture.Destination));
            Assert.False(File.Exists(fixture.Slot.ReceiptPath));
        }
        Assert.Empty(Directory.GetFiles(fixture.Root, "*.tmp", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData("ReceiptStaged")]
    [InlineData("ArchiveCommitted")]
    public async Task Cancellation_RespectsTheArchiveCommitPoint(string phase)
    {
        using var fixture = new Fixture();
        await new RootPackagePublisher().PublishAsync(fixture.Request, Package("old"));
        var old = Snapshot(fixture.Destination, fixture.Slot.ReceiptPath);
        var candidate = Package("new");
        using var cancellation = new CancellationTokenSource();
        var publisher = new RootPackagePublisher(stage => { if (stage.ToString() == phase) { cancellation.Cancel(); } });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => publisher.PublishAsync(fixture.Request, candidate, cancellation.Token));
        if (phase == "ReceiptStaged") { AssertSnapshot(old, fixture.Destination, fixture.Slot.ReceiptPath); }
        else
        {
            Assert.Equal(candidate.ArchiveBytes.ToArray(), File.ReadAllBytes(fixture.Destination));
            Assert.Equal(old[1].Bytes, File.ReadAllBytes(fixture.Slot.ReceiptPath));
        }
        Assert.Empty(Directory.GetFiles(fixture.Root, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task DefaultRepairAndCanonicalReuse_DoNotDependOnGzipBytes()
    {
        using var fixture = new Fixture();
        var request = fixture.Request with { Destination = fixture.Slot.DefaultPackagePath };
        var candidate = Package();
        Directory.CreateDirectory(fixture.Slot.StateDirectory);
        File.WriteAllBytes(request.Destination, [1, 2, 3]);
        Assert.True((await new RootPackagePublisher().PublishAsync(request, candidate)).Changed);
        using var input = new MemoryStream(candidate.ArchiveBytes.ToArray());
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var tar = new MemoryStream();
        gzip.CopyTo(tar);
        using var alternative = new MemoryStream();
        using (var compressor = new GZipStream(alternative, CompressionLevel.NoCompression, leaveOpen: true)) { compressor.Write(tar.ToArray()); }
        Assert.False(candidate.ArchiveBytes.AsSpan().SequenceEqual(alternative.ToArray()));
        File.WriteAllBytes(request.Destination, alternative.ToArray());
        File.WriteAllText(fixture.Slot.ReceiptPath, "historical non-default receipt");
        var before = Snapshot(request.Destination, fixture.Slot.ReceiptPath);
        Assert.False((await new RootPackagePublisher().PublishAsync(request, candidate)).Changed);
        AssertSnapshot(before, request.Destination, fixture.Slot.ReceiptPath);
        var old = TypeGenerationArchiveReader.Read(alternative.ToArray().ToImmutableArray());
        Assert.Equal(candidate.IndexJson.ToArray(), old.IndexJson.ToArray());
        Assert.Equal(candidate.TypesJson.ToArray(), old.TypesJson.ToArray());
    }

    [Fact]
    public async Task IndependentArchiveValidation_RejectsMalformedCandidatesAndRepairsOnlyTheDefault()
    {
        using var fixture = new Fixture();
        var candidate = Package();
        var defaultRequest = fixture.Request with { Destination = fixture.Slot.DefaultPackagePath };
        await new RootPackagePublisher().PublishAsync(defaultRequest, candidate);
        foreach (var fault in new[] { "truncated", "trailing", "second-member", "checksum", "extra-entry", "duplicate-entry", "link", "unsafe-name", "damaged-json" })
        {
            var bytes = InvalidArchive(candidate, fault);
            Assert.Throws<InvalidDataException>(() => TypeGenerationArchiveReader.Read(bytes.ToImmutableArray()));
            var previous = Snapshot(defaultRequest.Destination);
            var invalid = new TypeGenerationPackage(candidate.IndexJson, candidate.TypesJson, bytes.ToImmutableArray());
            await Assert.ThrowsAsync<InvalidDataException>(() => new RootPackagePublisher().PublishAsync(defaultRequest, invalid));
            AssertSnapshot(previous, defaultRequest.Destination);
            File.WriteAllBytes(defaultRequest.Destination, bytes);
            Assert.True((await new RootPackagePublisher().PublishAsync(defaultRequest, candidate)).Changed);
        }
        var malformedJson = new TypeGenerationPackage(Encoding.UTF8.GetBytes("{}").ToImmutableArray(), candidate.TypesJson, candidate.ArchiveBytes);
        var before = Snapshot(defaultRequest.Destination);
        await Assert.ThrowsAsync<InvalidDataException>(() => new RootPackagePublisher().PublishAsync(defaultRequest, malformedJson));
        AssertSnapshot(before, defaultRequest.Destination);
    }

    [Fact]
    public async Task ProcessInterruption_BeforeAndBetweenCommitsPreservesTheOwnershipBoundary()
    {
        var configuration = typeof(PackageOwnershipTests).Assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()!.Configuration;
        var helper = Path.Combine(RealProjectFixture.RepositoryRoot, "src", "Azure.Deployments.Extensibility.TypeGeneration.Tests",
            "Fixtures", "BuildPackage", "BuildLogInspector", "bin", configuration, "net10.0", "BuildLogInspector.dll");
        foreach (var existing in new[] { false, true })
        {
            foreach (var phase in new[] { "ReceiptStaged", "ArchiveCommitted" })
            {
                using var fixture = new Fixture();
                if (existing) { await new RootPackagePublisher().PublishAsync(fixture.Request, Package("old")); }
                var before = existing ? Snapshot(fixture.Destination, fixture.Slot.ReceiptPath) : [];
                var result = await RealProjectFixture.RunProcessAsync(fixture.Root, [helper, "publish-crash", fixture.Root, fixture.Destination, phase]);
                Assert.True(result.ExitCode == 73, result.Output + result.Error);
                Assert.Single(Directory.GetFiles(fixture.Slot.StateDirectory, "package-ownership.*.tmp"));
                if (phase == "ArchiveCommitted")
                {
                    Assert.True(File.Exists(fixture.Destination));
                    await Assert.ThrowsAsync<PackageOwnershipException>(() => new RootPackagePublisher().PublishAsync(fixture.Request, Package("new")));
                    Assert.Throws<PackageOwnershipException>(() => PackageOwnership.Clean(fixture.Slot, fixture.Destination, []));
                    File.Delete(fixture.Destination);
                }
                else if (existing) { AssertSnapshot(before, fixture.Destination, fixture.Slot.ReceiptPath); }
                else { Assert.False(File.Exists(fixture.Destination)); }
                var externalStaging = Directory.GetFiles(fixture.Root, ".bicep-typegen-*.tmp");
                PackageOwnership.Clean(fixture.Slot, fixture.Destination, []);
                Assert.Empty(Directory.GetFiles(fixture.Slot.StateDirectory, "package-ownership.*.tmp"));
                Assert.All(externalStaging, path => Assert.True(File.Exists(path)));
                Assert.True((await new RootPackagePublisher().PublishAsync(fixture.Request, Package("recovered"))).Changed);
            }
        }
    }

    [Fact]
    public async Task SelectedFrameworkAllowsExternalOutput_AndOtherSlotFailureDoesNotRollItBack()
    {
        using var fixture = new Fixture();
        var selected = fixture.Request with { DeclaredFrameworks = ["net10.0", "netstandard2.0"], FrameworkSelector = "net10.0" };
        var first = await new RootPackagePublisher().PublishAsync(selected, Package());
        var snapshot = Snapshot(first.Path, fixture.Slot.ReceiptPath);
        var secondSlot = fixture.Slot with { TargetFramework = "netstandard2.0", IntermediateDirectory = Path.Combine(fixture.Root, "other-obj") };
        var second = new PackageOutputRequest(secondSlot, secondSlot.DefaultPackagePath, [], ["net10.0", "netstandard2.0"]);
        await Assert.ThrowsAsync<PackagePublicationException>(() => new RootPackagePublisher(stage =>
        {
            if (stage == PackagePublicationStage.BeforeArchiveCommit) { throw new IOException("Second framework failed."); }
        }).PublishAsync(second, Package("other")));
        AssertSnapshot(snapshot, first.Path, fixture.Slot.ReceiptPath);
        Assert.False(File.Exists(second.Destination));
        await Assert.ThrowsAsync<PackageOwnershipException>(() => new RootPackagePublisher().PublishAsync(
            selected with { FrameworkSelector = "netstandard2.0" }, Package()));
    }

    [Fact]
    public async Task DefaultPublication_CancellationAndAtomicFailureLeaveThePreviousArchive()
    {
        using var fixture = new Fixture();
        var request = fixture.Request with { Destination = fixture.Slot.DefaultPackagePath };
        await new RootPackagePublisher().PublishAsync(request, Package("old"));
        var before = Snapshot(request.Destination);
        using var cancellation = new CancellationTokenSource();
        await Assert.ThrowsAsync<OperationCanceledException>(() => new RootPackagePublisher(stage =>
        {
            if (stage == PackagePublicationStage.BeforeArchiveCommit) { cancellation.Cancel(); }
        }).PublishAsync(request, Package("new"), cancellation.Token));
        AssertSnapshot(before, request.Destination);
        var error = await Assert.ThrowsAsync<PackagePublicationException>(() => new RootPackagePublisher(stage =>
        {
            if (stage == PackagePublicationStage.BeforeArchiveCommit) { throw new IOException("Atomic replacement fault."); }
        }).PublishAsync(request, Package("new")));
        Assert.False(error.ArchiveCommitted);
        AssertSnapshot(before, request.Destination);
        Assert.Empty(Directory.GetFiles(fixture.Root, "*.tmp", SearchOption.AllDirectories));
    }

    private static byte[] InvalidArchive(TypeGenerationPackage package, string fault)
    {
        var bytes = package.ArchiveBytes.ToArray();
        if (fault == "truncated") { return bytes[..^4]; }
        if (fault == "trailing") { return [.. bytes, 1, 2, 3]; }
        if (fault == "second-member") { return [.. bytes, .. bytes]; }
        if (fault == "checksum") { bytes[^8] ^= 0x7f; return bytes; }
        using var archive = new MemoryStream();
        using (var gzip = new GZipStream(archive, CompressionLevel.Optimal, leaveOpen: true))
        using (var tar = new TarWriter(gzip, TarEntryFormat.Ustar, leaveOpen: true))
        {
            var entry = new UstarTarEntry(fault == "link" ? TarEntryType.SymbolicLink : TarEntryType.RegularFile,
                fault == "unsafe-name" ? "../index.json" : "index.json");
            if (fault == "link") { entry.LinkName = "types.json"; }
            else { entry.DataStream = new MemoryStream(fault == "damaged-json" ? Encoding.UTF8.GetBytes("{") : package.IndexJson.ToArray()); }
            tar.WriteEntry(entry);
            tar.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, "types.json") { DataStream = new MemoryStream(package.TypesJson.ToArray()) });
            if (fault is "extra-entry" or "duplicate-entry")
            {
                tar.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, fault == "extra-entry" ? "extra.json" : "index.json") { DataStream = new MemoryStream([1]) });
            }
        }
        return archive.ToArray();
    }

    [Fact]
    public async Task ChangingDestinationAndCleaningMissingOutputs_NeverFollowsHistory()
    {
        using var fixture = new Fixture();
        await new RootPackagePublisher().PublishAsync(fixture.Request, Package());
        var historical = Snapshot(fixture.Destination, fixture.Slot.ReceiptPath);
        var next = Path.Combine(fixture.Root, "next.tgz");
        PackageOwnership.Clean(fixture.Slot, next, []);
        AssertSnapshot(historical, fixture.Destination, fixture.Slot.ReceiptPath);
        PackageOwnership.Clean(fixture.Slot, null, []);
        AssertSnapshot(historical, fixture.Destination, fixture.Slot.ReceiptPath);
        await new RootPackagePublisher().PublishAsync(fixture.Request with { Destination = next }, Package("next"));
        Assert.True(File.Exists(fixture.Destination));
        File.Delete(next);
        PackageOwnership.Clean(fixture.Slot, next, []);
        Assert.False(File.Exists(fixture.Slot.ReceiptPath));
        Assert.True(File.Exists(fixture.Destination));
        File.WriteAllText(fixture.Slot.ReceiptPath, "{malformed historical receipt}");
        Assert.Single(PackageOwnership.Clean(fixture.Slot, next, []));
        Assert.True(File.Exists(fixture.Slot.ReceiptPath));
    }

    [Theory]
    [InlineData("own-receipt")]
    [InlineData("project")]
    [InlineData("protected-missing")]
    [InlineData("directory")]
    [InlineData("multi-target-external")]
    public async Task UnsafeDestinations_AreRejectedBeforeAnyPublicationOrCleanup(string fault)
    {
        using var fixture = new Fixture();
        var destination = fault switch
        {
            "own-receipt" => fixture.Slot.ReceiptPath,
            "project" => fixture.Slot.ProjectPath,
            "directory" => fixture.Root,
            _ => fixture.Destination,
        };
        var request = fixture.Request with
        {
            Destination = destination,
            ProtectedPaths = fault == "protected-missing" ? [destination] : [],
            DeclaredFrameworks = fault == "multi-target-external" ? ["net10.0", "netstandard2.0"] : ["net10.0"],
        };
        var error = await Record.ExceptionAsync(() => new RootPackagePublisher().PublishAsync(request, Package()));
        Assert.NotNull(error);
        Assert.False(File.Exists(fixture.Slot.ReceiptPath));
        if (fault != "multi-target-external")
        {
            Assert.ThrowsAny<Exception>(() => PackageOwnership.Clean(fixture.Slot, destination, request.ProtectedPaths));
        }
    }

    private static TypeGenerationPackage Package(string version = "1") => new TypeGenerationPackageGenerator().Generate(
        new ExtensionTypeSemanticModel { Name = "Example", Version = version, ResourceTypes = [Resource("R", ["v"], Object("Body", Property("value")))] }).Package!;
    private static (byte[] Bytes, DateTime Time)[] Snapshot(params string[] paths) =>
        paths.Select(path => (File.ReadAllBytes(path), File.GetLastWriteTimeUtc(path))).ToArray();
    private static void AssertSnapshot((byte[] Bytes, DateTime Time)[] values, params string[] paths)
    {
        for (var index = 0; index < paths.Length; index++)
        {
            Assert.Equal(values[index].Bytes, File.ReadAllBytes(paths[index]));
            Assert.Equal(values[index].Time, File.GetLastWriteTimeUtc(paths[index]));
        }
    }
    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "TypeGenerationOwnershipTests", Guid.NewGuid().ToString("N"));
        public PackageOutputSlot Slot { get; }
        public string Destination { get; }
        public PackageOutputRequest Request => new(Slot, Destination, [], [Slot.TargetFramework]);
        public Fixture(bool inside = false)
        {
            Directory.CreateDirectory(Root);
            Slot = new(Path.Combine(Root, "Root.csproj"), "net10.0", Path.Combine(Root, "obj"));
            Destination = Path.Combine(inside ? Slot.IntermediateDirectory : Root, "custom.tgz");
        }
        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
