using System.Buffers.Text;
using System.Security.Cryptography;
using Olve.Utilities.Stores;

namespace Olve.WebKVM.Devices;

/// <summary>
/// Checks the device link's <c>Authorization</c> header before the upgrade: <c>Device &lt;credential&gt;</c> (base64url,
/// 32 bytes) of a known device, revoked ones included so they can be told to reset, or <c>Setup &lt;setup code&gt;</c>
/// of an open setup. Anything else is refused (401). Failed setup codes count towards <see cref="SetupAttempts"/>.
/// Neither the header nor what it carries is ever logged.
/// </summary>
public sealed class DeviceLinkAccess(EntityStore<Device> devices, DeviceSetups setups, SetupAttempts attempts, ILogger<DeviceLinkAccess> logger)
{
    public DeviceLinkCaller? Authenticate(string? authorization)
    {
        var space = authorization?.IndexOf(' ', StringComparison.Ordinal) ?? -1;
        if (authorization is null || space <= 0)
        {
            return null;
        }

        var scheme = authorization[..space];
        var value = authorization[(space + 1)..].Trim();
        if (string.Equals(scheme, "Device", StringComparison.OrdinalIgnoreCase))
        {
            return DeviceOf(value);
        }

        return string.Equals(scheme, "Setup", StringComparison.OrdinalIgnoreCase) ? SetupOf(value) : null;
    }

    private DeviceCaller? DeviceOf(string value)
    {
        Span<byte> credential = stackalloc byte[DeviceCredentials.Length];
        if (value.Length != Base64Url.GetEncodedLength(DeviceCredentials.Length)
            || !Base64Url.TryDecodeFromChars(value, credential, out var written)
            || written != DeviceCredentials.Length)
        {
            return null;
        }

        var hash = Convert.FromHexString(DeviceCredentials.Hash(credential));
        CryptographicOperations.ZeroMemory(credential);
        Device? found = null;
        foreach (var device in devices.List())
        {
            if (device.CredentialHash.Length == hash.Length * 2
                && CryptographicOperations.FixedTimeEquals(hash, Convert.FromHexString(device.CredentialHash)))
            {
                found = device;
            }
        }

        return found is null ? null : new DeviceCaller(found);
    }

    private SetupCaller? SetupOf(string value)
    {
        if (attempts.IsLimited)
        {
            logger.LogWarning("A setup code was refused unchecked: {Limit} failed within {Window} s.", SetupAttempts.Limit, SetupAttempts.Window.TotalSeconds);
            return null;
        }

        if (SetupCodes.Normalize(value) is { } code && setups.FindByCode(code) is { } id)
        {
            return new SetupCaller(id);
        }

        attempts.Fail();
        logger.LogInformation("A device link upgrade with an unknown setup code was refused.");
        return null;
    }
}
