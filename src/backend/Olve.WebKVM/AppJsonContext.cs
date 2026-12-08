using System.Text.Json.Serialization;
using Olve.Utilities.Ids;
using Olve.WebKVM.Devices;
using Olve.WebKVM.Machines;
using Olve.WebKVM.Presets;
using Olve.WebKVM.Switches;

namespace Olve.WebKVM;

// Source-generated JSON for AOT: the persisted store snapshots (the API's JSON context is generated
// from the contract). Each Id<T> is registered explicitly so its closed generic is statically
// reachable here (the Id<T> converter is reflection-based — see docs/design/template.md §1.4a).
[JsonSerializable(typeof(KvmSwitch))]
[JsonSerializable(typeof(IReadOnlyList<KvmSwitch>))]
[JsonSerializable(typeof(Id<KvmSwitch>))]
[JsonSerializable(typeof(Device))]
[JsonSerializable(typeof(IReadOnlyList<Device>))]
[JsonSerializable(typeof(Id<Device>))]
[JsonSerializable(typeof(Machine))]
[JsonSerializable(typeof(IReadOnlyList<Machine>))]
[JsonSerializable(typeof(Id<Machine>))]
[JsonSerializable(typeof(Preset))]
[JsonSerializable(typeof(IReadOnlyList<Preset>))]
[JsonSerializable(typeof(Id<Preset>))]
internal partial class AppJsonContext : JsonSerializerContext;
