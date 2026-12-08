using System.Security.Cryptography;

namespace Olve.WebKVM.Devices;

/// <summary>Device credentials: 32 random bytes, kept only as their SHA-256.</summary>
public static class DeviceCredentials
{
    public const int Length = 32;

    public static byte[] New() => RandomNumberGenerator.GetBytes(Length);

    public static string Hash(ReadOnlySpan<byte> credential) => Convert.ToHexStringLower(SHA256.HashData(credential));
}
