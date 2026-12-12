// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Security.Cryptography;

namespace Azure.Deployments.Extensibility.TypeGeneration;

internal static class TypeGenerationBytes
{
    public static string Hex(ReadOnlySpan<byte> bytes)
    {
        const string digits = "0123456789abcdef";
        var result = new char[checked(bytes.Length * 2)];
        for (var index = 0; index < bytes.Length; index++)
        {
            result[index * 2] = digits[bytes[index] >> 4];
            result[index * 2 + 1] = digits[bytes[index] & 15];
        }
        return new string(result);
    }

    public static string Sha256(ReadOnlySpan<byte> bytes)
    {
#if NETSTANDARD2_0
        using var sha256 = SHA256.Create();
        return Hex(sha256.ComputeHash(bytes.ToArray()));
#else
        return Hex(SHA256.HashData(bytes));
#endif
    }
}
