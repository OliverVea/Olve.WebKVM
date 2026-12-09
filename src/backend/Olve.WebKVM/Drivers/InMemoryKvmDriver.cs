using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Olve.Results;
using Olve.Utilities.Ids;
using Olve.WebKVM.Switches;

namespace Olve.WebKVM.Drivers;

/// <summary>
/// A driver with no hardware: each switch is on, its input a number in memory starting at 1, whatever its address.
/// Development (<c>appsettings.Development.json</c>) and the tests run it. <see cref="Simulating"/> makes one that acts
/// like a KC-KVM842 (<c>Kvm:InMemory:Simulate</c>): sources on inputs 1 to 3 and a sleeping PC on input 4, a monitor
/// on the output, the controller's serial log as numbered lines (sent again on each connect, as a XIAO does), and
/// <see cref="PressDelay"/> per press. Input 1 sends 4K120 4:4:4 over FRL with DSC and input 2 4K120 4:2:0 over TMDS,
/// in the lines prod's KVM logged for fortress before and after its fallback on 2026-12-09. Input 3's picture can't be
/// trained to the monitor (the output fails, as test-kvm's did from 09:29 that day), and input 4 retries with no video
/// (as test-kvm's input 1 overnight); input 4 tells no signal.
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
                foreach (var line in Routed(kvmSwitch, input))
                {
                    Send(kvmSwitch.Id, line);
                }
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
                for (var round = 0; round < SignalParser.Repeats; round++)
                {
                    foreach (var text in Asleep(port))
                    {
                        _ = Serial(kvmSwitch, text);
                    }
                }

                continue;
            }

            foreach (var token in new[] { "PlugRxDetect", "PlugRxInputLock", "RxReceiving" })
            {
                _ = Serial(kvmSwitch, $"Port{port}:{token}");
            }
        }

        _ = Routed(kvmSwitch, _inputs.GetValueOrDefault(kvmSwitch.Id, 1));
        return log;
    }

    // Under _lock. The routing change to the input, then the signal it sends.
    private List<KvmLogLine> Routed(KvmSwitch kvmSwitch, int input)
    {
        var port = OutputPort - input;
        string[] signal = input switch
        {
            1 =>
            [
                $"Port{port}:Rx FRL 0->2, set 1",
                $"Port{port}:DSC detected, 7",
                $"Port{port}:Get Vic = [76]",
                "Port4:Get Vic = [76]",
                "Port4:Y1Y0 = 2,2",
                "Port4:Tx Pixel Frequency = 593, 24bit, Lane = 600",
                "Port4:new FRL2 Manual Trigger",
                "Port4:PlugTxStable",
                "Port4:FRL2 Success",
                "118:1,1,0,1920,0,2200,0,1, 1,0,8191,0,0,0,  0x2,0x22,0xed,0x1c,0x23",
            ],
            2 =>
            [
                $"Port{port}:Rx FRL 2->0, set 1",
                $"Port{port}:Get Vic = [76]",
                "Port4:Get Vic = [76]",
                "Port4:Y1Y0 = 3,2",
                "Port4:Rate 2->0",
                "Port4:Tx Pixel Frequency = 593, 24bit, Lane = 593",
                "Port4:Normal TMDS setup",
                "Port4:PlugTxStable",
                "118:1,1,0,1920,2160,2200,2250,120, 8,10,72,88,44,148,  0x4,0x0,0x0,0x0,0x20",
            ],
            3 =>
            [
                $"Port{port}:Get Vic = [76]",
                "Port4:Get Vic = [76]",
                "Port4:Y1Y0 = 2,2",
                .. Enumerable.Range(0, SignalParser.Repeats).SelectMany(_ => FailingOutput(port)),
            ],
            _ => [],
        };
        return [Serial(kvmSwitch, $"Routing Change Port{port}=>TxA"), .. signal.Select(text => Serial(kvmSwitch, text))];
    }

    // One round of an input whose PC sleeps: it powers up, trains, and times out without a lock (test-kvm, 2026-12-09).
    private static string[] Asleep(int port) =>
    [
        $"---------------Port{port} Power Up------------",
        $"Port{port}:Rx FRL 0->0, set 1",
        $"Port{port}:Rx FRL 0->3, set 1",
        $"Port{port}:PlugRxPlugged",
        $"Port{port}:FRL EQ done",
        $"Port{port}:FLT Clear",
        "<<<< TIMOUT: HPD TOGGLE >>>>",
        $"Port{port}:RxHpd Toggled",
        $"Port{port}:Disable Rx Hpa 0...",
        $"--------------Port{port} Power Down-----------",
        $"Port{port}:PlugRxDetect",
    ];

    // One round of an output that can't train its link to the monitor (test-kvm, 2026-12-09 09:29).
    private static string[] FailingOutput(int port) =>
    [
        "Port4:Tx Pixel Frequency = 593, 24bit, Lane = 600",
        "Port4:Set TMDS to 1...",
        "Port4:new FRL2 Manual Trigger",
        "Port4:AVMUTE Disable...",
        "Port4:HdmiMode = 1",
        "Port4:PlugTxStable",
        "Port4:FRL2 failure restart",
        "Port4:Toggle Tx HPD...",
        "Port4:FRL2 Fail",
        "Port4:Set Tx HDCP Cipher Disable",
        "Port4:Set TMDS to 0...",
        "Port4:PlugTxVideoUnlocked",
        "Port4:PlugTxTransmitVideo",
        $"Port{port}:Get Vic = [76]",
        "Port4:Get Vic = [76]",
        "Port4:Y1Y0 = 2,2",
    ];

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
