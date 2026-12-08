using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Olve.Results;
using Olve.Utilities.Ids;
using Olve.WebKVM.Switches;

namespace Olve.WebKVM.Drivers;

/// <summary>
/// A driver with no hardware: each switch is on, its input a number in memory starting at 1, whatever its address.
/// Development (<c>appsettings.Development.json</c>) and the tests run it. <see cref="Simulating"/> makes one that acts
/// like a KC-KVM842 (<c>Kvm:InMemory:Simulate</c>): sources on inputs 1 to 3 and none on input 4, a monitor on the
/// output, the controller's serial log as numbered lines (sent again on each connect, as a XIAO does), and
/// <see cref="PressDelay"/> per press.
/// </summary>
public sealed class InMemoryKvmDriver : IKvmDriver
{
    /// <summary>How long a simulated press takes before the switch shows the input: about the JP1 strobe.</summary>
    public static readonly TimeSpan PressDelay = TimeSpan.FromMilliseconds(1200);

    private const string Boot = "5e11";
    private const int OutputPort = 4;

    // One lock for the inputs, the logs and the streams: a stream's first state and the changes after it never
    // cross, so a stream sees every change after its first state, in order.
    private readonly Lock _lock = new();
    private readonly Dictionary<Id<KvmSwitch>, int> _inputs = [];
    private readonly Dictionary<Id<KvmSwitch>, List<KvmLogLine>> _logs = [];
    private readonly List<Subscriber> _subscribers = [];
    private readonly TimeProvider? _simulating;

    public InMemoryKvmDriver()
    {
    }

    private InMemoryKvmDriver(TimeProvider time) => _simulating = time;

    /// <summary>A driver that simulates a KC-KVM842 per switch, its presses waiting on <paramref name="time"/>.</summary>
    public static InMemoryKvmDriver Simulating(TimeProvider time) => new(time);

    public async Task<Result> SetInputAsync(KvmSwitch kvmSwitch, int input, CancellationToken cancellationToken)
    {
        if (_simulating is { } time)
        {
            lock (_lock)
            {
                Send(kvmSwitch.Id, new KvmLogLine(KvmLogSource.Xiao, $"Pressing the button of input {input}"));
            }

            await Task.Delay(PressDelay, time, cancellationToken);
        }

        lock (_lock)
        {
            _inputs[kvmSwitch.Id] = input;
            if (_simulating is not null && input <= OutputPort)
            {
                Send(kvmSwitch.Id, Serial(kvmSwitch, $"Routing Change Port{OutputPort - input}=>TxA"));
            }

            Send(kvmSwitch.Id, new KvmStateChanged(StateOf(kvmSwitch.Id)));
        }

        return Result.Success();
    }

    public async IAsyncEnumerable<DriverEvent> StreamEventsAsync(
        KvmSwitch kvmSwitch,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var subscriber = Subscribe(kvmSwitch);
        try
        {
            await foreach (var driverEvent in subscriber.Events.Reader.ReadAllAsync(cancellationToken))
            {
                yield return driverEvent;
            }
        }
        finally
        {
            Unsubscribe(subscriber);
        }
    }

    private Subscriber Subscribe(KvmSwitch kvmSwitch)
    {
        var subscriber = new Subscriber(kvmSwitch.Id, Channel.CreateUnbounded<DriverEvent>(new UnboundedChannelOptions { SingleReader = true }));
        lock (_lock)
        {
            subscriber.Events.Writer.TryWrite(new KvmStateChanged(StateOf(kvmSwitch.Id)));
            if (_simulating is not null)
            {
                foreach (var line in LogOf(kvmSwitch))
                {
                    subscriber.Events.Writer.TryWrite(line);
                }
            }

            _subscribers.Add(subscriber);
        }

        return subscriber;
    }

    private void Unsubscribe(Subscriber subscriber)
    {
        lock (_lock)
        {
            _subscribers.Remove(subscriber);
        }
    }

    // Under _lock.
    private void Send(Id<KvmSwitch> switchId, DriverEvent driverEvent)
    {
        foreach (var subscriber in _subscribers)
        {
            if (subscriber.SwitchId == switchId)
            {
                subscriber.Events.Writer.TryWrite(driverEvent);
            }
        }
    }

    // Under _lock. The switch's serial log so far, starting with the controller's boot.
    private List<KvmLogLine> LogOf(KvmSwitch kvmSwitch)
    {
        if (_logs.TryGetValue(kvmSwitch.Id, out var log))
        {
            return log;
        }

        _logs[kvmSwitch.Id] = log = [];
        _ = Serial(kvmSwitch, "KC_KVM8401BA_GSV6705_APMCC_4X1_1L");
        foreach (var token in new[] { "PlugTxReset", "PlugTxHpdAntiDither", "PlugTxEdid", "PlugTxTransmitVideo" })
        {
            _ = Serial(kvmSwitch, $"Port{OutputPort}:{token}");
        }

        for (var input = 1; input <= Math.Min(kvmSwitch.InputCount, OutputPort); input++)
        {
            var port = OutputPort - input;
            if (input == OutputPort)
            {
                _ = Serial(kvmSwitch, $"--------------Port{port} Power Down-----------");
                continue;
            }

            foreach (var token in new[] { "PlugRxDetect", "PlugRxInputLock", "RxReceiving" })
            {
                _ = Serial(kvmSwitch, $"Port{port}:{token}");
            }
        }

        var active = _inputs.GetValueOrDefault(kvmSwitch.Id, 1);
        _ = Serial(kvmSwitch, $"Routing Change Port{OutputPort - active}=>TxA");
        return log;
    }

    // Under _lock. Numbers the line and keeps it in the switch's log.
    private KvmLogLine Serial(KvmSwitch kvmSwitch, string text)
    {
        var log = LogOf(kvmSwitch);
        var line = new KvmLogLine(KvmLogSource.Serial, text) { Boot = Boot, Sequence = log.Count + 1 };
        log.Add(line);
        return line;
    }

    // Under _lock.
    private KvmState StateOf(Id<KvmSwitch> switchId) => new(KvmPower.On, _inputs.GetValueOrDefault(switchId, 1));

    private sealed record Subscriber(Id<KvmSwitch> SwitchId, Channel<DriverEvent> Events);
}
