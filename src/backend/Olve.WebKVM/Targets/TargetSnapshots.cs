using System.Text.Json;
using Olve.WebKVM.Machines;
using Olve.WebKVM.Profiles;

namespace Olve.WebKVM.Targets;

/// <summary>The machine and profile stores' snapshots (<c>machines.json</c>, <c>profiles.json</c>).</summary>
public static class TargetSnapshots
{
    public static byte[] Write(IReadOnlyList<Machine> machines) =>
        JsonSerializer.SerializeToUtf8Bytes(machines, AppJsonContext.Default.IReadOnlyListMachine);

    public static IReadOnlyList<Machine>? ReadMachines(byte[] bytes) =>
        JsonSerializer.Deserialize(bytes, AppJsonContext.Default.IReadOnlyListMachine);

    public static byte[] Write(IReadOnlyList<Profile> profiles) =>
        JsonSerializer.SerializeToUtf8Bytes(profiles, AppJsonContext.Default.IReadOnlyListProfile);

    public static IReadOnlyList<Profile>? ReadProfiles(byte[] bytes) =>
        JsonSerializer.Deserialize(bytes, AppJsonContext.Default.IReadOnlyListProfile);
}
