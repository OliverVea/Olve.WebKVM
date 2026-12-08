using Olve.Results;
using Olve.Utilities.Ids;
using Olve.WebKVM.Drivers;
using Olve.WebKVM.Switches;

namespace Olve.WebKVM.Requests;

/// <summary>Why a switch can't take a request now, and the seconds to wait when known.</summary>
public sealed record SwitchUnavailable(ResultProblem Problem, int? RetryAfter);

/// <summary>
/// Whether a switch can take a request now: observed on (<see cref="SwitchService"/>, never a live read) or, for a
/// switch that doesn't report its state, connected to its XIAO.
/// </summary>
public sealed class SwitchRequestChecks(SwitchReconnects reconnects, TimeProvider time)
{
    public const int StartingRetryAfterSeconds = 3;

    /// <summary>Why the switch can't take a request now; null when it can.</summary>
    public SwitchUnavailable? Unavailable(SwitchReading reading)
    {
        if (!reading.Connected)
        {
            return new(new ResultProblem("The XIAO of switch '{0}' is not answering.", reading.Switch.Key)
            {
                Tags = ["xiao-unreachable"],
                IsRetryable = true,
            }, SecondsToReconnect(reading.Switch.Id));
        }

        // A switch that doesn't report its state is unknown by design: connected is all it can show.
        if (!reading.Switch.ReadsState)
        {
            return null;
        }

        return reading.State?.Power switch
        {
            null => new(new ResultProblem("The XIAO of switch '{0}' has not reported the switch's state.", reading.Switch.Key)
            {
                Tags = ["xiao-unreachable"],
                IsRetryable = true,
            }, null),
            KvmPower.Off => new(new ResultProblem("Switch '{0}' is off.", reading.Switch.Key) { Tags = ["kvm-off"] }, null),
            KvmPower.Starting => new(new ResultProblem("Switch '{0}' is starting.", reading.Switch.Key)
            {
                Tags = ["kvm-starting"],
                IsRetryable = true,
            }, StartingRetryAfterSeconds),
            _ => null,
        };
    }

    // Rounded up and at least 1; null before the first report or while a connect attempt is under way.
    private int? SecondsToReconnect(Id<KvmSwitch> switchId) =>
        reconnects.DueAt(switchId) is { } due ? Math.Max(1, (int)Math.Ceiling((due - time.GetUtcNow()).TotalSeconds)) : null;
}
