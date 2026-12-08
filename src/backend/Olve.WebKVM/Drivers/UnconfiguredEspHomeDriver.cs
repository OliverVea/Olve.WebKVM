using System.Runtime.CompilerServices;
using Olve.Results;
using Olve.WebKVM.Switches;

namespace Olve.WebKVM.Drivers;

/// <summary>
/// The ESPHome driver of a service without <c>Kvm:EspHome</c> credentials: it reaches no XIAO, so every ESPHome switch
/// stays unavailable and a press fails, naming the missing keys. Device switches are unaffected.
/// </summary>
public sealed class UnconfiguredEspHomeDriver : IKvmDriver
{
    public const string Reason =
        "no ESPHome credentials are configured (Kvm:EspHome:Username, Kvm:EspHome:Password).";

    public Task<Result> SetInputAsync(KvmSwitch kvmSwitch, int input, CancellationToken cancellationToken) =>
        Task.FromResult<Result>(new ResultProblem("Switch '{0}': {1}", kvmSwitch.Key, Reason));

    public async IAsyncEnumerable<DriverEvent> StreamEventsAsync(KvmSwitch kvmSwitch, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.CompletedTask;
        throw new InvalidOperationException($"Switch '{kvmSwitch.Key}': {Reason}");
#pragma warning disable CS0162 // An iterator needs a yield; this one never gets there.
        yield break;
#pragma warning restore CS0162
    }
}
