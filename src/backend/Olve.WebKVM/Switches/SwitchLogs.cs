using System.Globalization;
using Olve.Utilities.Ids;
using Olve.WebKVM.Drivers;
using Olve.WebKVM.Streaming;

namespace Olve.WebKVM.Switches;

/// <summary>
/// Each switch's log: the last <see cref="Capacity"/> lines the service received in this run, memory only, written by
/// <see cref="SwitchMonitor"/>. A numbered line a XIAO sends again (its latest chunk on every connect, its replay
/// button) is no new line: its boot and sequence number say so. Line ids are <c>&lt;epoch&gt;-&lt;seq&gt;</c> with the
/// event stream's epoch, so a cursor from another run is unknown. Each new line goes to <see cref="OnAppended"/>'s
/// handlers, in order, which publish it.
/// </summary>
public sealed class SwitchLogs(ChangeBroadcaster broadcaster, TimeProvider time)
{
    public const int Capacity = 500;

    private readonly Lock _lock = new();
    private readonly Dictionary<Id<KvmSwitch>, Log> _logs = [];
    private readonly List<Action<Id<KvmSwitch>, SwitchLogEntry>> _appended = [];

    /// <summary>Runs <paramref name="handler"/> for each new line, under the log's lock, so lines go out in order.</summary>
    public void OnAppended(Action<Id<KvmSwitch>, SwitchLogEntry> handler)
    {
        lock (_lock)
        {
            _appended.Add(handler);
        }
    }

    /// <summary>Keeps the line and hands it to the handlers; null for a line the XIAO already sent.</summary>
    public SwitchLogEntry? Append(Id<KvmSwitch> switchId, KvmLogLine line)
    {
        lock (_lock)
        {
            if (!_logs.TryGetValue(switchId, out var log))
            {
                log = new Log();
                _logs[switchId] = log;
            }

            if (line is { Boot: { } boot, Sequence: { } sequence })
            {
                if (log.LastBoot == boot && sequence <= log.LastSequence)
                {
                    return null;
                }

                log.LastBoot = boot;
                log.LastSequence = sequence;
            }

            log.Seq++;
            var entry = new SwitchLogEntry(IdOf(log.Seq), log.Seq, line.Source, line.Text, time.GetUtcNow());
            log.Lines.Enqueue(entry);
            if (log.Lines.Count > Capacity)
            {
                log.Lines.Dequeue();
            }

            foreach (var handler in _appended)
            {
                handler(switchId, entry);
            }

            return entry;
        }
    }

    /// <summary>
    /// The lines kept, or those after <paramref name="after"/>; not complete when <paramref name="after"/> is unknown
    /// (another run, another switch's, not an id) or lines after it are no longer kept.
    /// </summary>
    public (IReadOnlyList<SwitchLogEntry> Lines, bool Complete) Read(Id<KvmSwitch> switchId, string? after)
    {
        lock (_lock)
        {
            var log = _logs.GetValueOrDefault(switchId);
            IReadOnlyList<SwitchLogEntry> kept = log is null ? [] : [.. log.Lines];
            if (after is null)
            {
                return (kept, true);
            }

            if (log is null || !TryParse(after, out var seq) || seq > log.Seq)
            {
                return (kept, false);
            }

            var first = kept.Count > 0 ? kept[0].Seq : log.Seq + 1;
            return ([.. kept.Where(l => l.Seq > seq)], seq >= first - 1);
        }
    }

    /// <summary>Drops a removed switch's log.</summary>
    public void Forget(Id<KvmSwitch> switchId)
    {
        lock (_lock)
        {
            _logs.Remove(switchId);
        }
    }

    private string IdOf(long seq) => $"{broadcaster.Epoch}-{seq.ToString(CultureInfo.InvariantCulture)}";

    private bool TryParse(string id, out long seq)
    {
        seq = 0;
        var dash = id.LastIndexOf('-');
        return dash > 0
               && id.AsSpan(0, dash).SequenceEqual(broadcaster.Epoch)
               && long.TryParse(id.AsSpan(dash + 1), NumberStyles.None, CultureInfo.InvariantCulture, out seq);
    }

    private sealed class Log
    {
        public Queue<SwitchLogEntry> Lines { get; } = new();

        public long Seq { get; set; }

        public string? LastBoot { get; set; }

        public long LastSequence { get; set; }
    }
}
