using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Olve.Results;
using Olve.WebKVM.Switches;

namespace Olve.WebKVM.Drivers;

/// <summary>
/// A driver with no hardware: each switch is on, its input a number in memory starting at 1. The default
/// (<c>Kvm:Driver</c>) until <see cref="EspHomeKvmDriver"/> talks to the XIAOs, and what tests switch.
/// </summary>
public sealed class InMemoryKvmDriver : IKvmDriver
{
    private readonly ConcurrentDictionary<string, int> _inputs = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<Channel<KvmEvent>, string> _subscribers = new();

    public Task<Result<KvmState>> ReadStateAsync(KvmSwitch kvmSwitch, CancellationToken cancellationToken) =>
        Task.FromResult<Result<KvmState>>(new KvmState(KvmPower.On, _inputs.GetValueOrDefault(kvmSwitch.Key, 1)));

    public Task<Result> SetInputAsync(KvmSwitch kvmSwitch, int input, CancellationToken cancellationToken)
    {
        _inputs[kvmSwitch.Key] = input;
        foreach (var (channel, key) in _subscribers)
        {
            if (string.Equals(key, kvmSwitch.Key, StringComparison.OrdinalIgnoreCase))
            {
                channel.Writer.TryWrite(new KvmStateChanged(input));
            }
        }

        return Task.FromResult(Result.Success());
    }

    public async IAsyncEnumerable<KvmEvent> StreamEventsAsync(
        KvmSwitch kvmSwitch,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var channel = Channel.CreateUnbounded<KvmEvent>();
        _subscribers[channel] = kvmSwitch.Key;
        try
        {
            await foreach (var kvmEvent in channel.Reader.ReadAllAsync(cancellationToken))
            {
                yield return kvmEvent;
            }
        }
        finally
        {
            _subscribers.TryRemove(channel, out _);
        }
    }
}
