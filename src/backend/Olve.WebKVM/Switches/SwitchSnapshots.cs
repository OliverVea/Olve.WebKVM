using System.Text.Json;
using System.Text.Json.Nodes;

namespace Olve.WebKVM.Switches;

/// <summary>
/// The switch store's snapshot (<c>switches.json</c>). A snapshot written before switches had a connection kind keeps
/// each switch's <c>Address</c> at the top level: it reads as an ESPHome connection at that address.
/// </summary>
public static class SwitchSnapshots
{
    public static byte[] Write(IReadOnlyList<KvmSwitch> switches) =>
        JsonSerializer.SerializeToUtf8Bytes(switches, AppJsonContext.Default.IReadOnlyListKvmSwitch);

    public static IReadOnlyList<KvmSwitch>? Read(byte[] bytes)
    {
        if (JsonNode.Parse(bytes) is not JsonArray stored)
        {
            return JsonSerializer.Deserialize(bytes, AppJsonContext.Default.IReadOnlyListKvmSwitch);
        }

        foreach (var kvmSwitch in stored.OfType<JsonObject>())
        {
            if (!kvmSwitch.ContainsKey(nameof(KvmSwitch.Connection)) && kvmSwitch.Remove(nameof(EspHomeConnection.Address), out var address))
            {
                kvmSwitch[nameof(KvmSwitch.Connection)] = new JsonObject
                {
                    ["kind"] = "esphome",
                    [nameof(EspHomeConnection.Address)] = address,
                };
            }
        }

        return stored.Deserialize(AppJsonContext.Default.IReadOnlyListKvmSwitch);
    }
}
