using Olve.WebKVM.Drivers;

namespace Olve.WebKVM.Switches;

/// <summary>
/// One line of a switch's log as the service keeps it: <see cref="Seq"/> counts the switch's lines in this run of the
/// service, and <see cref="Id"/> is <c>&lt;epoch&gt;-&lt;seq&gt;</c>.
/// </summary>
public sealed record SwitchLogEntry(string Id, long Seq, KvmLogSource Source, string Text, DateTimeOffset ReceivedAt);
