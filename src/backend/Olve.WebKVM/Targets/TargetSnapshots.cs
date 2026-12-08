using System.Text.Json;
using Olve.WebKVM.Machines;
using Olve.WebKVM.Presets;

namespace Olve.WebKVM.Targets;

/// <summary>The machine and preset stores' snapshots (<c>machines.json</c>, <c>presets.json</c>).</summary>
public static class TargetSnapshots
{
    public static byte[] Write(IReadOnlyList<Machine> machines) =>
        JsonSerializer.SerializeToUtf8Bytes(machines, AppJsonContext.Default.IReadOnlyListMachine);

    public static IReadOnlyList<Machine>? ReadMachines(byte[] bytes) =>
        JsonSerializer.Deserialize(bytes, AppJsonContext.Default.IReadOnlyListMachine);

    public static byte[] Write(IReadOnlyList<Preset> presets) =>
        JsonSerializer.SerializeToUtf8Bytes(presets, AppJsonContext.Default.IReadOnlyListPreset);

    public static IReadOnlyList<Preset>? ReadPresets(byte[] bytes) =>
        JsonSerializer.Deserialize(bytes, AppJsonContext.Default.IReadOnlyListPreset);
}
