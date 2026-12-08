using System.Runtime.CompilerServices;
using Olve.Results;
using Olve.WebKVM.Devices;
using Olve.WebKVM.Switches;

namespace Olve.WebKVM.Drivers;

/// <summary>
/// The driver of device switches (<see cref="DeviceConnection"/>): the device connects to the service
/// (<see cref="DeviceHub"/>), so a stream waits for its socket and follows it until it closes, and a press goes out on
/// it. A device that isn't connected leaves its switch unavailable.
/// </summary>
public sealed class DeviceKvmDriver(DeviceHub hub) : IKvmDriver
{
    public Task<Result> SetInputAsync(KvmSwitch kvmSwitch, int input, CancellationToken cancellationToken) =>
        kvmSwitch.Connection is DeviceConnection connection
            ? hub.PressAsync(connection.DeviceId, input, cancellationToken)
            : Task.FromResult<Result>(new ResultProblem("Switch '{0}' is not a device switch.", kvmSwitch.Key));

    public async IAsyncEnumerable<DriverEvent> StreamEventsAsync(KvmSwitch kvmSwitch, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (kvmSwitch.Connection is not DeviceConnection connection)
        {
            throw new InvalidOperationException($"Switch '{kvmSwitch.Key}' is not a device switch.");
        }

        var session = await hub.WaitForSessionAsync(connection.DeviceId, cancellationToken);
        using var subscription = session.Subscribe();
        await foreach (var driverEvent in subscription.Reader.ReadAllAsync(cancellationToken))
        {
            yield return driverEvent;
        }
    }
}
