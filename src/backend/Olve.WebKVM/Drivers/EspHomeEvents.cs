using System.Text.Json;
using System.Text.RegularExpressions;

namespace Olve.WebKVM.Drivers;

/// <summary>
/// Reads one connection's events from an ESPHome web server (<c>web_server</c> version 3, as of ESPHome 2026.11):
/// <list type="bullet">
/// <item><c>ping</c>: first the page config (title, uptime …), then the uptime every 10 s. The first one means the link
/// is up (<see cref="XiaoConnected"/>).</item>
/// <item><c>state</c>: one entity's state as JSON, <c>id</c> being <c>&lt;domain&gt;/&lt;name&gt;</c>. Every entity is
/// listed once on connect, then each change. Read: <see cref="ActiveInputId"/> (<c>starting</c>, <c>off</c> or the
/// input) and <see cref="KvmLogId"/> (the controller's serial log, one chunk per line).</item>
/// <item><c>log</c>: one line of the XIAO's own log, ANSI-coloured (<c>[I][kvm:123]: KVM on, input 4</c>). Only
/// tag <c>kvm</c> is passed on: its one-liners on power, input changes and presses.</item>
/// </list>
/// A XIAO without "Active input" (firmware that does not read JP1) reports no state, so its switch stays unknown; that
/// is logged once for a switch set to report its state (<c>readsState</c>).
/// </summary>
internal sealed partial class EspHomeEvents(string switchKey, bool readsState, ILogger logger)
{
    /// <summary>The JP1 state sensor (<c>common/kvm-jp1-state.yaml</c>).</summary>
    public const string ActiveInputId = "text_sensor/Active input";

    /// <summary>The serial log chunks (<c>common/kvm-serial-log.yaml</c>).</summary>
    public const string KvmLogId = "text_sensor/KVM log";

    private const string KvmTag = "kvm";

    private bool _connected;
    private bool _reportsState;
    private bool _toldNoState;

    public IEnumerable<DriverEvent> Read(string eventType, string data) =>
        eventType switch
        {
            "ping" => Ping(),
            "state" => State(data),
            "log" => Log(data),
            _ => [],
        };

    private IEnumerable<DriverEvent> Ping()
    {
        if (!_connected)
        {
            _connected = true;
            return [new XiaoConnected()];
        }

        // By the first 10 s ping the connect listing is long done: without "Active input" by then, there is none.
        if (readsState && !_reportsState && !_toldNoState)
        {
            _toldNoState = true;
            logger.LogWarning(
                "Switch {Key} is set to report its state but its XIAO has no 'Active input' sensor (its firmware does not read JP1): it reads unknown.",
                switchKey);
        }

        return [];
    }

    private IEnumerable<DriverEvent> State(string data)
    {
        if (ReadEntity(data) is not { } entity)
        {
            logger.LogWarning("Switch {Key} sent a state event that is not an entity's JSON state.", switchKey);
            return [];
        }

        var (id, state) = entity;
        switch (id)
        {
            case ActiveInputId:
                _reportsState = true;
                if (ParseActiveInput(state) is { } kvmState)
                {
                    return [new KvmStateChanged(kvmState)];
                }

                // Empty only between the XIAO's start and its first JP1 reading; keep what was shown.
                if (state.Length > 0)
                {
                    logger.LogWarning("Switch {Key} reports Active input '{State}', which is no state.", switchKey, state);
                }

                return [];
            case KvmLogId when state.Length > 0:
                return [ParseChunk(state)];
            default:
                return [];
        }
    }

    private static IEnumerable<DriverEvent> Log(string data)
    {
        var line = LogLine().Match(AnsiColour().Replace(data, string.Empty).TrimEnd());
        return line.Success && line.Groups["tag"].Value == KvmTag
            ? [new KvmLogLine(KvmLogSource.Xiao, line.Groups["text"].Value)]
            : [];
    }

    private static (string Id, string State)? ReadEntity(string data)
    {
        try
        {
            using var json = JsonDocument.Parse(data);
            var root = json.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
                && root.TryGetProperty("state", out var state) && state.ValueKind == JsonValueKind.String
                ? (id.GetString()!, state.GetString()!)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary><c>starting</c>, <c>off</c> or the input number; null for anything else.</summary>
    internal static KvmState? ParseActiveInput(string state) =>
        state switch
        {
            "starting" => new KvmState(KvmPower.Starting, null),
            "off" => new KvmState(KvmPower.Off, null),
            _ when int.TryParse(state, System.Globalization.NumberStyles.None, null, out var input) && input >= 1 =>
                new KvmState(KvmPower.On, input),
            _ => null,
        };

    /// <summary>
    /// A chunk is <c>[&lt;device&gt; &lt;boot&gt;.&lt;seq&gt;] &lt;text&gt;</c>, with <c> replay</c> after the sequence
    /// number when the "Replay KVM log" button sent it again. Anything else is passed on whole.
    /// </summary>
    internal static KvmLogLine ParseChunk(string chunk)
    {
        var match = Chunk().Match(chunk);
        return match.Success
            ? new KvmLogLine(KvmLogSource.Serial, match.Groups["text"].Value)
            {
                Boot = match.Groups["boot"].Value,
                Sequence = long.Parse(match.Groups["seq"].Value, System.Globalization.CultureInfo.InvariantCulture),
                Replay = match.Groups["replay"].Success,
            }
            : new KvmLogLine(KvmLogSource.Serial, chunk);
    }

    [GeneratedRegex(@"\x1B\[[0-9;]*m")]
    private static partial Regex AnsiColour();

    // [<level>][<tag>:<line>]: <text>, with the thread's name in brackets after the line on other threads.
    [GeneratedRegex(@"^\[[A-Z]{0,2}\]\[(?<tag>[^:\]]+):\d+\](?:\[[^\]]*\])?: (?<text>.*)$", RegexOptions.Singleline)]
    private static partial Regex LogLine();

    [GeneratedRegex(@"^\[\S+ (?<boot>[0-9a-f]{4})\.(?<seq>\d+)(?<replay> replay)?\] (?<text>.*)$", RegexOptions.Singleline)]
    private static partial Regex Chunk();
}
