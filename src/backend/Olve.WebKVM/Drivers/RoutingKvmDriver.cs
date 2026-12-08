using Olve.Results;
using Olve.WebKVM.Switches;

namespace Olve.WebKVM.Drivers;

/// <summary>
/// The service's <see cref="IKvmDriver"/>: each switch goes to the driver of its connection's kind. ESPHome switches to
/// the driver <c>Kvm:Driver</c> names, device switches to <see cref="DeviceKvmDriver"/>.
/// </summary>
public sealed class RoutingKvmDriver(IKvmDriver espHome, DeviceKvmDriver devices) : IKvmDriver
{
    public Task<Result> SetInputAsync(KvmSwitch kvmSwitch, int input, CancellationToken cancellationToken) =>
        DriverOf(kvmSwitch).SetInputAsync(kvmSwitch, input, cancellationToken);

    public IAsyncEnumerable<DriverEvent> StreamEventsAsync(KvmSwitch kvmSwitch, CancellationToken cancellationToken) =>
        DriverOf(kvmSwitch).StreamEventsAsync(kvmSwitch, cancellationToken);

    private IKvmDriver DriverOf(KvmSwitch kvmSwitch) => kvmSwitch.Connection is DeviceConnection ? devices : espHome;
}
