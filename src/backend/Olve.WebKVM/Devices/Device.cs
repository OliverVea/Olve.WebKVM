using System.Text.Json.Serialization;
using Olve.Utilities.Ids;
using Olve.Utilities.Lookup;
using Olve.WebKVM.Switches;

namespace Olve.WebKVM.Devices;

/// <summary>
/// A XIAO running WebKVM's own firmware, made by device setup: its switch, the SHA-256 of its credential (the credential
/// itself is never stored) and the firmware it last reported. Kept across restarts (<c>devices.json</c>). A revoked
/// device stays as a tombstone, so it is told to reset to setup when it next connects.
/// </summary>
public sealed record Device(
    Id<Device> Id,
    Id<KvmSwitch> SwitchId,
    string CredentialHash,
    string Firmware,
    DateTimeOffset CreatedAt,
    DateTimeOffset? RevokedAt) : IHasId<Id<Device>>
{
    [JsonIgnore]
    public bool IsRevoked => RevokedAt is not null;
}
