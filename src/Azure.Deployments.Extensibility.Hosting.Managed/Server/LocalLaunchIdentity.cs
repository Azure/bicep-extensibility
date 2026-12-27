// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Azure.Deployments.Extensibility.Hosting.Managed.Server;

internal sealed class LocalLaunchIdentity(X509Certificate2 server, X509Certificate2 client) : IDisposable
{
    private const int MaxCertificateSize = 16 * 1024;
    private const int MaxKeyNameSize = 256;

    public X509Certificate2 Server { get; } = server;

    public bool MatchesClient(X509Certificate2 certificate) =>
        CryptographicOperations.FixedTimeEquals(certificate.RawData, client.RawData);

    // The format is documented in docs/contract/contract.md, "Local Launch Authentication", and written by the Bicep CLI.
    public static Task<LocalLaunchIdentity> ReadAsync(Stream input) => ReadAsync(input, TimeSpan.FromSeconds(30));

    internal static async Task<LocalLaunchIdentity> ReadAsync(Stream input, TimeSpan timeLimit)
    {
        using var timeout = new CancellationTokenSource(timeLimit);
        var header = new byte[16];
        await input.ReadExactlyAsync(header, timeout.Token).AsTask().WaitAsync(timeout.Token);
        var version = BinaryPrimitives.ReadInt32BigEndian(header);
        var serverLength = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(4));
        var clientLength = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(8));
        var keyNameLength = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(12));
        if (version != 1 || serverLength is <= 0 or > MaxCertificateSize ||
            clientLength is <= 0 or > MaxCertificateSize || keyNameLength is < 0 or > MaxKeyNameSize)
        {
            throw new InvalidOperationException("Invalid local extension authentication bootstrap.");
        }

        var serverBytes = new byte[serverLength];
        var serverRead = input.ReadExactlyAsync(serverBytes, timeout.Token).AsTask();
        try
        {
            await serverRead.WaitAsync(timeout.Token);
            var clientBytes = new byte[clientLength];
            var keyName = new byte[keyNameLength];
            await input.ReadExactlyAsync(clientBytes, timeout.Token).AsTask().WaitAsync(timeout.Token);
            await input.ReadExactlyAsync(keyName, timeout.Token).AsTask().WaitAsync(timeout.Token);
            var trailingBytes = await input.ReadAsync(new byte[1], timeout.Token).AsTask().WaitAsync(timeout.Token);
            if (trailingBytes != 0)
            {
                throw new InvalidOperationException("Unexpected data after local extension authentication bootstrap.");
            }

            var serverCertificate = LoadServer(serverBytes, keyName);
            try
            {
                if (!serverCertificate.HasPrivateKey)
                {
                    throw new InvalidOperationException("The local extension server identity requires a private key.");
                }

                return new(serverCertificate, X509CertificateLoader.LoadCertificate(clientBytes));
            }
            catch
            {
                serverCertificate.Dispose();
                throw;
            }
        }
        finally
        {
            // A timed-out read can still own the buffer until its underlying stream operation finishes.
            _ = serverRead.ContinueWith(completed =>
            {
                _ = completed.Exception;
                CryptographicOperations.ZeroMemory(serverBytes);
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    private static X509Certificate2 LoadServer(byte[] serverBytes, byte[] keyName)
    {
        if (keyName.Length == 0)
        {
            var storageFlags = OperatingSystem.IsLinux()
                ? X509KeyStorageFlags.EphemeralKeySet
                : X509KeyStorageFlags.DefaultKeySet;
            return X509CertificateLoader.LoadPkcs12(serverBytes, null, storageFlags);
        }

        if (!OperatingSystem.IsWindows())
        {
            throw new InvalidOperationException("The local extension bootstrap does not match the current platform.");
        }

        using var key = CngKey.Open(Encoding.UTF8.GetString(keyName));
        using var algorithm = new ECDsaCng(key);
        using var certificate = X509CertificateLoader.LoadCertificate(serverBytes);
        return certificate.CopyWithPrivateKey(algorithm);
    }

    public void Dispose()
    {
        Server.Dispose();
        client.Dispose();
    }
}
