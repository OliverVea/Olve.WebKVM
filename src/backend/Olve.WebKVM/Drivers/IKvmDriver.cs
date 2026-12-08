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
    /// <summary>Switches to <paramref name="input"/> (from 1) by pressing its front button.</summary>
    Task<Result> SetInputAsync(KvmSwitch kvmSwitch, int input, CancellationToken cancellationToken);

    /// <summary>
    /// The switch's current state first (<see cref="KvmStateChanged"/>), then its state changes and log lines
    /// (<see cref="KvmLogLine"/>) as they happen. A driver with a link may say <see cref="XiaoConnected"/> first, and a
    /// XIAO that can't read its switch's state sends none. Ends when the link to the XIAO drops (an exception says
    /// why); <see cref="Switches.SwitchMonitor"/> reconnects, so a driver never retries by itself.
    /// </summary>
    IAsyncEnumerable<DriverEvent> StreamEventsAsync(KvmSwitch kvmSwitch, CancellationToken cancellationToken);
}
