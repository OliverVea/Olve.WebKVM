using System.Security.Cryptography;

namespace Olve.WebKVM.Devices;

/// <summary>
/// The service's half of one setup's key exchange: an ephemeral P-256 key and a nonce, committed to first
/// (<c>setup-commit</c>), revealed once the device sent its own (<c>setup-reveal</c>).
/// </summary>
public sealed class SetupKeyExchange(ECDiffieHellman key, byte[] nonce) : IDisposable
{
    public byte[] PublicKey { get; } = SetupCrypto.PublicKey(key);

    public byte[] Nonce { get; } = nonce;

    public byte[] Commitment => SetupCrypto.Commitment(PublicKey, Nonce);

    public static SetupKeyExchange Create() =>
        new(ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256), RandomNumberGenerator.GetBytes(SetupCrypto.NonceLength));

    /// <summary>The confirmation code and the sealing key; null when the device's key or nonce is malformed.</summary>
    public SetupDerivation? Derive(ReadOnlySpan<byte> devicePublicKey, ReadOnlySpan<byte> deviceNonce)
    {
        if (deviceNonce.Length != SetupCrypto.NonceLength || SetupCrypto.SharedSecret(key, devicePublicKey) is not { } shared)
        {
            return null;
        }

        try
        {
            return new SetupDerivation(
                SetupCrypto.ConfirmationCode(devicePublicKey, PublicKey, deviceNonce, Nonce),
                SetupCrypto.SealingKey(shared, deviceNonce, Nonce));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(shared);
        }
    }

    public void Dispose() => key.Dispose();
}
