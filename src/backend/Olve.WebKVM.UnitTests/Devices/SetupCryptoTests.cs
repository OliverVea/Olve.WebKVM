using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.Json;
using Olve.WebKVM.Devices;

namespace Olve.WebKVM.UnitTests.Devices;

/// <summary>
/// The setup key exchange against its fixed vector (<c>src/spec/device/examples/setup-vector.json</c>), which the
/// firmware's tests check too, and the setup examples that carry its values.
/// </summary>
public sealed class SetupCryptoTests
{
    private static readonly string Examples = Path.Combine(AppContext.BaseDirectory, "device-examples");
    private static readonly JsonElement Vector = Read("setup-vector.json");

    [Test]
    public async Task TheVector_GivesItsCommitment_SharedSecret_Code_SealingKey_AndSealedCredential()
    {
        using var service = Key("servicePrivateKey", "servicePublicKey");
        using var device = Key("devicePrivateKey", "devicePublicKey");
        var devicePublicKey = Hex("devicePublicKey");
        var servicePublicKey = Hex("servicePublicKey");
        var deviceNonce = Hex("deviceNonce");
        var serviceNonce = Hex("serviceNonce");

        var shared = SetupCrypto.SharedSecret(service, devicePublicKey)!;
        var sealingKey = SetupCrypto.SealingKey(shared, deviceNonce, serviceNonce);

        await Assert.That(SetupCrypto.PublicKey(service)).IsEquivalentTo(servicePublicKey);
        await Assert.That(SetupCrypto.Commitment(servicePublicKey, serviceNonce)).IsEquivalentTo(Value("commitment"));
        await Assert.That(shared).IsEquivalentTo(Value("sharedSecret"));
        await Assert.That(SetupCrypto.SharedSecret(device, servicePublicKey)).IsEquivalentTo(Value("sharedSecret"));
        await Assert.That(SetupCrypto.ConfirmationCode(devicePublicKey, servicePublicKey, deviceNonce, serviceNonce))
            .IsEqualTo(Vector.GetProperty("confirmationCode").GetProperty("value").GetString());
        await Assert.That(sealingKey).IsEquivalentTo(Value("sealingKey"));
        await Assert.That(SetupCrypto.Seal(sealingKey, Text("deviceId"), Hex("credential"), Hex("gcmNonce"))).IsEquivalentTo(Value("sealed"));
        await Assert.That($"Device {Base64Url.EncodeToString(Hex("credential"))}").IsEqualTo(Text("credentialHeader"));
    }

    [Test]
    public async Task TheSetupExamples_CarryTheVector()
    {
        var commit = Read("service/setup-commit.json");
        var key = Read("device/setup-key.json");
        var reveal = Read("service/setup-reveal.json");
        var credential = Read("service/credential.json");

        await Assert.That(commit.GetProperty("commitment").GetString()).IsEqualTo(Base64Url.EncodeToString(Value("commitment")));
        await Assert.That(key.GetProperty("publicKey").GetString()).IsEqualTo(Base64Url.EncodeToString(Hex("devicePublicKey")));
        await Assert.That(key.GetProperty("nonce").GetString()).IsEqualTo(Base64Url.EncodeToString(Hex("deviceNonce")));
        await Assert.That(reveal.GetProperty("publicKey").GetString()).IsEqualTo(Base64Url.EncodeToString(Hex("servicePublicKey")));
        await Assert.That(reveal.GetProperty("nonce").GetString()).IsEqualTo(Base64Url.EncodeToString(Hex("serviceNonce")));
        await Assert.That(credential.GetProperty("deviceId").GetString()).IsEqualTo(Text("deviceId"));
        await Assert.That(credential.GetProperty("sealed").GetString()).IsEqualTo(Base64Url.EncodeToString(Value("sealed")));
    }

    [Test]
    public async Task TheService_UnsealsNothingItDidNotSeal_TheDeviceIdIsBound()
    {
        var sealingKey = Value("sealingKey");
        var sealedCredential = Value("sealed");
        using var gcm = new AesGcm(sealingKey, SetupCrypto.TagLength);
        var plain = new byte[sealedCredential.Length - SetupCrypto.GcmNonceLength - SetupCrypto.TagLength];

        gcm.Decrypt(sealedCredential[..12], sealedCredential[12..^16], sealedCredential[^16..], plain, System.Text.Encoding.UTF8.GetBytes(Text("deviceId")));

        await Assert.That(plain).IsEquivalentTo(Hex("credential"));
        await Assert.That(() => gcm.Decrypt(sealedCredential[..12], sealedCredential[12..^16], sealedCredential[^16..], plain, "another-device"u8))
            .Throws<AuthenticationTagMismatchException>();
    }

    [Test]
    public async Task SharedSecret_RefusesAKeyThatIsNotAnUncompressedPointOnTheCurve()
    {
        using var service = Key("servicePrivateKey", "servicePublicKey");
        var offCurve = Hex("devicePublicKey");
        offCurve[^1] ^= 1;
        var compressed = Hex("devicePublicKey");
        compressed[0] = 0x02;

        await Assert.That(SetupCrypto.SharedSecret(service, offCurve)).IsNull();
        await Assert.That(SetupCrypto.SharedSecret(service, compressed)).IsNull();
        await Assert.That(SetupCrypto.SharedSecret(service, Hex("devicePublicKey")[..33])).IsNull();
    }

    [Test]
    public async Task AKeyExchange_DerivesWhatTheDeviceDerives()
    {
        using var service = SetupKeyExchange.Create();
        using var device = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var deviceNonce = RandomNumberGenerator.GetBytes(SetupCrypto.NonceLength);
        var devicePublicKey = SetupCrypto.PublicKey(device);

        var derived = service.Derive(devicePublicKey, deviceNonce)!;
        var shared = SetupCrypto.SharedSecret(device, service.PublicKey)!;

        await Assert.That(service.Commitment).IsEquivalentTo(SetupCrypto.Commitment(service.PublicKey, service.Nonce));
        await Assert.That(derived.ConfirmationCode).IsEqualTo(SetupCrypto.ConfirmationCode(devicePublicKey, service.PublicKey, deviceNonce, service.Nonce));
        await Assert.That(derived.SealingKey).IsEquivalentTo(SetupCrypto.SealingKey(shared, deviceNonce, service.Nonce));
        await Assert.That(derived.ConfirmationCode).Matches("^[0-9]{6}$");
        await Assert.That(service.Derive(devicePublicKey, deviceNonce[..8])).IsNull();
    }

    private static ECDiffieHellman Key(string privateKey, string publicKey)
    {
        var q = Hex(publicKey);
        return ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            D = Hex(privateKey),
            Q = new ECPoint { X = q[1..33], Y = q[33..] },
        });
    }

    private static string Text(string name) => Vector.GetProperty(name).GetString()!;

    private static byte[] Hex(string name) => Convert.FromHexString(Text(name));

    private static byte[] Value(string name) => Convert.FromHexString(Vector.GetProperty(name).GetProperty("value").GetString()!);

    private static JsonElement Read(string path) =>
        JsonDocument.Parse(File.ReadAllBytes(Path.Combine(Examples, path))).RootElement;
}
