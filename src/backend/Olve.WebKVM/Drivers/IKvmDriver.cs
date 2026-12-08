using Olve.Results;
using Olve.WebKVM.Switches;

namespace Olve.WebKVM.Drivers;

/// <summary>
/// The link to the XIAO inside one switch. State comes from the switch itself (the bottom board's JP1
/// status lines and the controller's serial log), never from a PC. A failure is a problem in the
/// <see cref="Result"/>, never an exception.
/// </summary>
public interface IKvmDriver
{
    /// <summary>The switch's state as its XIAO reports it; a failure means the XIAO did not answer.</summary>
    Task<Result<KvmState>> ReadStateAsync(KvmSwitch kvmSwitch, CancellationToken cancellationToken);

    /// <summary>Switches to <paramref name="input"/> (from 1) by pressing its front button.</summary>
    Task<Result> SetInputAsync(KvmSwitch kvmSwitch, int input, CancellationToken cancellationToken);

    /// <summary>
    /// The switch's current state first (<see cref="KvmStateChanged"/>), then its state changes and serial log lines
    /// as they happen. Ends when the link to the XIAO drops; <see cref="Switches.SwitchMonitor"/> reconnects.
    /// </summary>
    IAsyncEnumerable<DriverEvent> StreamEventsAsync(KvmSwitch kvmSwitch, CancellationToken cancellationToken);
}
