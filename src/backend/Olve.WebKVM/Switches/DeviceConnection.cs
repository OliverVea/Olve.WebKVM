using Olve.Utilities.Ids;
using Olve.WebKVM.Devices;

namespace Olve.WebKVM.Switches;

/// <summary>A XIAO running WebKVM's own firmware, which connects to the service as <paramref name="DeviceId"/>.</summary>
public sealed record DeviceConnection(Id<Device> DeviceId) : SwitchConnection;
