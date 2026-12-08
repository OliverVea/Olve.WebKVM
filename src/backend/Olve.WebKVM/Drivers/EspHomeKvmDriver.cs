using Olve.Results;
using Olve.WebKVM.Switches;

namespace Olve.WebKVM.Drivers;

/// <summary>
/// The driver for the XIAO ESP32C3s running ESPHome inside the switches, through each one's ESPHome web
/// server at <c>Kvm:Switches:&lt;key&gt;:Address</c>. A stub: it contacts nothing and answers a problem.
/// </summary>
/// <remarks>
/// TODO: read state and the serial log from the web server's event stream (<c>GET /events</c>: <c>state</c>
/// events for the JP1 input sensor, <c>log</c> events for the controller's TX lines); switch through its
/// REST API (<c>POST /button/…/press</c> on the input's front button). The entity ids come from the
/// switches' ESPHome configs; web server credentials, if any, come from user secrets.
/// </remarks>
public sealed class EspHomeKvmDriver(KvmSettings settings) : IKvmDriver
{
    public Task<Result<KvmState>> ReadStateAsync(KvmSwitch kvmSwitch, CancellationToken cancellationToken) =>
        Task.FromResult<Result<KvmState>>(NotContacted(kvmSwitch, "read"));

    public Task<Result> SetInputAsync(KvmSwitch kvmSwitch, int input, CancellationToken cancellationToken) =>
        Task.FromResult<Result>(NotContacted(kvmSwitch, "switch"));

    public IAsyncEnumerable<DriverEvent> StreamEventsAsync(KvmSwitch kvmSwitch, CancellationToken cancellationToken) =>
        AsyncEnumerable.Empty<DriverEvent>();

    private ResultProblem NotContacted(KvmSwitch kvmSwitch, string action) =>
        settings.Find(kvmSwitch.Key)?.Address is { } address
            ? new ResultProblem("The ESPHome driver can't {0} yet: switch '{1}' at {2} was not contacted.", action, kvmSwitch.Key, address)
            : new ResultProblem("Switch '{0}' has no address (Kvm:Switches:{0}:Address).", kvmSwitch.Key);
}
