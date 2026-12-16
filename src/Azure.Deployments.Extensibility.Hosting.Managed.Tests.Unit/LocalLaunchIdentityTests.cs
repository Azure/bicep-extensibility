// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Azure.Deployments.Extensibility.Hosting.Managed.Server;
using FluentAssertions;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Xunit;

namespace Azure.Deployments.Extensibility.Hosting.Managed.Tests.Unit;

public class LocalLaunchIdentityTests
{
    [Fact]
    public async Task ReadAsync_ValidBootstrap_ReturnsServerIdentityAndClientPin()
    {
        using var server = CreateCertificate();
        using var client = CreateCertificate();
        using var input = CreateBootstrap(server.Export(X509ContentType.Pfx), client.RawData);

        using var identity = await LocalLaunchIdentity.ReadAsync(input);

        identity.Server.HasPrivateKey.Should().BeTrue();
        identity.MatchesClient(client).Should().BeTrue();
        identity.MatchesClient(server).Should().BeFalse();
    }

    [Theory]
    [InlineData(2, 100, 100, 0)]
    [InlineData(1, 0, 100, 0)]
    [InlineData(1, -1, 100, 0)]
    [InlineData(1, 16 * 1024 + 1, 100, 0)]
    [InlineData(1, 100, 0, 0)]
    [InlineData(1, 100, 16 * 1024 + 1, 0)]
    [InlineData(1, 100, 100, -1)]
    [InlineData(1, 100, 100, 257)]
    public async Task ReadAsync_InvalidHeader_RejectsBootstrap(int version, int serverLength, int clientLength, int keyNameLength)
    {
        using var input = new MemoryStream(CreateHeader(version, serverLength, clientLength, keyNameLength));

        var read = () => LocalLaunchIdentity.ReadAsync(input);

        await read.Should().ThrowAsync<InvalidOperationException>().WithMessage("Invalid local extension authentication bootstrap.");
    }

    [Fact]
    public async Task ReadAsync_TruncatedPayload_RejectsBootstrap()
    {
        using var input = new MemoryStream([.. CreateHeader(1, 100, 100, 0), .. new byte[10]]);

        var read = () => LocalLaunchIdentity.ReadAsync(input);

        await read.Should().ThrowAsync<EndOfStreamException>();
    }

    [Fact]
    public async Task ReadAsync_TrailingData_RejectsBootstrap()
    {
        using var server = CreateCertificate();
        using var client = CreateCertificate();
        using var input = CreateBootstrap(server.Export(X509ContentType.Pfx), client.RawData, trailingData: [0]);

        var read = () => LocalLaunchIdentity.ReadAsync(input);

        await read.Should().ThrowAsync<InvalidOperationException>().WithMessage("Unexpected data after local extension authentication bootstrap.");
    }

    [Fact]
    public async Task ReadAsync_ServerIdentityWithoutPrivateKey_RejectsBootstrap()
    {
        using var server = CreateCertificate();
        using var publicOnly = X509CertificateLoader.LoadCertificate(server.RawData);
        using var client = CreateCertificate();
        using var input = CreateBootstrap(publicOnly.Export(X509ContentType.Pfx), client.RawData);

        var read = () => LocalLaunchIdentity.ReadAsync(input);

        await read.Should().ThrowAsync<InvalidOperationException>().WithMessage("The local extension server identity requires a private key.");
    }

    [Fact]
    public async Task ReadAsync_WindowsNamedKey_LoadsServerIdentityFromTheKey()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var keyName = $"Bicep-Test-{Guid.NewGuid():N}";
        using var key = CngKey.Create(CngAlgorithm.ECDsaP256, keyName);
        try
        {
            X509Certificate2 server;
            using (var algorithm = new ECDsaCng(key))
            {
                var request = new CertificateRequest("CN=localhost", algorithm, HashAlgorithmName.SHA256);
                server = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
            }

            using (server)
            using (var client = CreateCertificate())
            using (var input = CreateBootstrap(server.RawData, client.RawData, keyName: Encoding.UTF8.GetBytes(keyName)))
            using (var identity = await LocalLaunchIdentity.ReadAsync(input))
            {
                identity.Server.HasPrivateKey.Should().BeTrue();
                identity.Server.RawData.Should().Equal(server.RawData);
                identity.MatchesClient(client).Should().BeTrue();
            }
        }
        finally
        {
            key.Delete();
        }
    }

    [Fact]
    public async Task ReadAsync_UnknownKeyName_RejectsBootstrap()
    {
        using var server = CreateCertificate();
        using var client = CreateCertificate();
        using var input = CreateBootstrap(server.RawData, client.RawData, keyName: Encoding.UTF8.GetBytes($"Missing-{Guid.NewGuid():N}"));

        var read = () => LocalLaunchIdentity.ReadAsync(input);

        if (OperatingSystem.IsWindows())
        {
            await read.Should().ThrowAsync<CryptographicException>();
        }
        else
        {
            await read.Should().ThrowAsync<InvalidOperationException>().WithMessage("The local extension bootstrap does not match the current platform.");
        }
    }

    private static MemoryStream CreateBootstrap(byte[] server, byte[] client, byte[]? keyName = null, byte[]? trailingData = null)
    {
        keyName ??= [];
        var input = new MemoryStream();
        input.Write(CreateHeader(1, server.Length, client.Length, keyName.Length));
        input.Write(server);
        input.Write(client);
        input.Write(keyName);
        input.Write(trailingData ?? []);
        input.Position = 0;
        return input;
    }

    private static byte[] CreateHeader(int version, int serverLength, int clientLength, int keyNameLength)
    {
        var header = new byte[16];
        BinaryPrimitives.WriteInt32BigEndian(header, version);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), serverLength);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(8), clientLength);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(12), keyNameLength);
        return header;
    }

    private static X509Certificate2 CreateCertificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
    }
}
