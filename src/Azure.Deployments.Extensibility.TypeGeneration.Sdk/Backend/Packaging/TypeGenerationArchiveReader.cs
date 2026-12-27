// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Formats.Tar;
using System.IO.Compression;
using System.IO.Hashing;
using Azure.Deployments.Extensibility.TypeGeneration.Backend.Serialization;
using Azure.Deployments.Extensibility.TypeGeneration.Backend.Validation;

namespace Azure.Deployments.Extensibility.TypeGeneration.Backend.Packaging;

internal static class TypeGenerationArchiveReader
{
    public static TypeGenerationSerializedPackage Read(ImmutableArray<byte> archive, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try { return ReadCore(archive, cancellationToken); }
        catch (Exception error) when (error is EndOfStreamException or ArgumentException or OverflowException)
        {
            throw new InvalidDataException("Invalid package archive: " + error.Message, error);
        }
    }

    private static TypeGenerationSerializedPackage ReadCore(ImmutableArray<byte> archive, CancellationToken cancellationToken)
    {
        Require(!archive.IsDefaultOrEmpty && archive.Length >= 18, "Missing or truncated gzip archive.");
        var bytes = archive.AsSpan();
        Require(bytes[0] == 0x1f && bytes[1] == 0x8b && bytes[2] == 8 && (bytes[3] & 0xe0) == 0, "Invalid gzip header.");
        var flags = bytes[3];
        var offset = 10;
        if ((flags & 4) != 0)
        {
            Require(offset + 2 <= bytes.Length - 8, "Truncated gzip extra field.");
            var length = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(offset, 2));
            offset += 2 + length;
            Require(offset <= bytes.Length - 8, "Truncated gzip extra data.");
        }
        if ((flags & 8) != 0) { SkipString(); }
        if ((flags & 16) != 0) { SkipString(); }
        if ((flags & 2) != 0)
        {
            Require(offset + 2 <= bytes.Length - 8, "Truncated gzip header checksum.");
            Require((ushort)Crc32.HashToUInt32(bytes[..offset]) == BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(offset, 2)), "Invalid gzip header checksum.");
            offset += 2;
        }
        var expandedLength = BinaryPrimitives.ReadUInt32LittleEndian(bytes[^4..]);
        Require(expandedLength <= int.MaxValue, "Archive exceeds the supported in-memory size.");
        using var compressed = new MemoryStream(archive.ToArray(), writable: false);
        compressed.Position = offset;
        using var exact = new SingleByteReadStream(compressed);
        byte[] tar;
        using (var deflate = new DeflateStream(exact, CompressionMode.Decompress, leaveOpen: true))
        {
            tar = ReadBounded(deflate, expandedLength, cancellationToken);
        }
        Require(compressed.Position == archive.Length - 8 && tar.LongLength == expandedLength,
            "Gzip must contain exactly one complete member without trailing data.");
        Require(Crc32.HashToUInt32(tar) == BinaryPrimitives.ReadUInt32LittleEndian(bytes[^8..^4]), "Invalid gzip content checksum.");
        Require(tar.Length >= 1024 && tar.Length % 512 == 0, "Invalid tar block layout.");
        using var input = new MemoryStream(tar, writable: false);
        using var reader = new TarReader(input);
        var files = new Dictionary<string, ImmutableArray<byte>>(StringComparer.Ordinal);
        for (var index = 0; index < 2; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entry = reader.GetNextEntry(copyData: false);
            Require(entry is UstarTarEntry or V7TarEntry && entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile, "Expected two regular root files without extended metadata entries.");
            Require(entry!.Name is TypeGenerationSerializedPackage.IndexFileName or TypeGenerationSerializedPackage.TypesFileName &&
                entry.LinkName.Length == 0 && entry.DataStream is not null, "Unexpected archive entry.");
            Require(entry.Length <= tar.Length, "Invalid entry size.");
            var data = ReadBounded(entry.DataStream!, entry.Length, cancellationToken);
            Require(data.LongLength == entry.Length && files.TryAdd(entry.Name, data.ToImmutableArray()), "Truncated or duplicate archive entry.");
        }
        var end = checked((int)((input.Position + 511) / 512 * 512));
        Require(end + 1024 <= tar.Length, "Missing tar end markers.");
        Require(reader.GetNextEntry() is null, "Unexpected additional archive entry.");
        for (var index = end; index < tar.Length; index++) { Require(tar[index] == 0, "Trailing nonzero tar data."); }
        var package = new TypeGenerationSerializedPackage(files[TypeGenerationSerializedPackage.IndexFileName], files[TypeGenerationSerializedPackage.TypesFileName]);
        var validated = TypeGenerationPackageValidator.Validate(package, cancellationToken: cancellationToken);
        Require(validated.Succeeded, string.Join("; ", validated.Diagnostics.Select(value => value.Message)));
        return package;

        void SkipString()
        {
            while (offset < archive.Length - 8 && archive[offset] != 0) { cancellationToken.ThrowIfCancellationRequested(); offset++; }
            Require(offset < archive.Length - 8, "Unterminated gzip header string.");
            offset++;
        }
    }

    private static byte[] ReadBounded(Stream stream, long limit, CancellationToken cancellationToken)
    {
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = stream.Read(buffer, 0, buffer.Length);
            if (read == 0) { break; }
            Require(output.Length + read <= limit, "Expanded content exceeds its declared size.");
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) { throw new InvalidDataException(message); }
    }

    // Prevent inflater read-ahead from hiding a second member or trailing bytes.
    private sealed class SingleByteReadStream(Stream source) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => source.Read(buffer, offset, Math.Min(count, 1));
        public override int Read(Span<byte> buffer) => source.Read(buffer[..Math.Min(buffer.Length, 1)]);
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
