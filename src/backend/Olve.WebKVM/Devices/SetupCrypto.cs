using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Olve.WebKVM.Devices;

/// <summary>
/// The derivations of the setup key exchange (the device contract's <c>setup-commit</c>, <c>setup-reveal</c> and
/// <c>credential</c>): the commitment, the 6-digit confirmation code, the sealing key and the sealed credential. The
/// firmware derives the same; <c>src/spec/device/examples/setup-vector.json</c> pins both sides.
/// </summary>
public static class SetupCrypto
{
    /// <summary>An uncompressed P-256 public key: 0x04, then X and Y.</summary>
    public const int PublicKeyLength = 65;

    public const int NonceLength = 16;
    public const int GcmNonceLength = 12;
    public const int TagLength = 16;
    public const int SealingKeyLength = 32;

    private static readonly byte[] CodeLabel = "webkvm-setup-v1"u8.ToArray();
    private static readonly byte[] SealingInfo = "webkvm-credential-v1"u8.ToArray();

    /// <summary>SHA-256 of the public key followed by the nonce.</summary>
    public static byte[] Commitment(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> nonce)
    {
        byte[] data = [.. publicKey, .. nonce];
        return SHA256.HashData(data);
    }

    /// <summary>The first 4 bytes of SHA-256(label ‖ Pd ‖ Ps ‖ Nd ‖ Ns), big-endian, mod 1 000 000, as 6 digits.</summary>
    public static string ConfirmationCode(
        ReadOnlySpan<byte> devicePublicKey,
        ReadOnlySpan<byte> servicePublicKey,
        ReadOnlySpan<byte> deviceNonce,
        ReadOnlySpan<byte> serviceNonce)
    {
        byte[] data = [.. CodeLabel, .. devicePublicKey, .. servicePublicKey, .. deviceNonce, .. serviceNonce];
        var number = BinaryPrimitives.ReadUInt32BigEndian(SHA256.HashData(data)) % 1_000_000;
        return number.ToString("D6", CultureInfo.InvariantCulture);
    }

    /// <summary>HKDF-SHA256 of the ECDH shared secret, with Nd ‖ Ns as salt.</summary>
    public static byte[] SealingKey(ReadOnlySpan<byte> sharedSecret, ReadOnlySpan<byte> deviceNonce, ReadOnlySpan<byte> serviceNonce)
    {
        byte[] salt = [.. deviceNonce, .. serviceNonce];
        return HKDF.DeriveKey(HashAlgorithmName.SHA256, sharedSecret.ToArray(), SealingKeyLength, salt, SealingInfo);
    }

    /// <summary>The GCM nonce, then the credential encrypted under the sealing key with the device id as associated data, then the tag.</summary>
    public static byte[] Seal(ReadOnlySpan<byte> sealingKey, string deviceId, ReadOnlySpan<byte> credential, ReadOnlySpan<byte> gcmNonce)
    {
        var sealedBytes = new byte[GcmNonceLength + credential.Length + TagLength];
        gcmNonce.CopyTo(sealedBytes);
        using var aes = new AesGcm(sealingKey, TagLength);
        aes.Encrypt(
            gcmNonce,
            credential,
            sealedBytes.AsSpan(GcmNonceLength, credential.Length),
            sealedBytes.AsSpan(GcmNonceLength + credential.Length),
            Encoding.UTF8.GetBytes(deviceId));
        return sealedBytes;
    }

    /// <summary>The x-coordinate of the P-256 ECDH result; null when <paramref name="otherPublicKey"/> is no point on the curve.</summary>
    public static byte[]? SharedSecret(ECDiffieHellman own, ReadOnlySpan<byte> otherPublicKey)
    {
        if (otherPublicKey.Length != PublicKeyLength || otherPublicKey[0] != 0x04)
        {
            return null;
        }

        try
        {
            using var other = ECDiffieHellman.Create(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint { X = otherPublicKey[1..33].ToArray(), Y = otherPublicKey[33..].ToArray() },
            });
            return own.DeriveRawSecretAgreement(other.PublicKey);
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    /// <summary>The key's public half, uncompressed.</summary>
    public static byte[] PublicKey(ECDiffieHellman key)
    {
        var q = key.ExportParameters(includePrivateParameters: false).Q;
        return [0x04, .. q.X!, .. q.Y!];
    }
}
