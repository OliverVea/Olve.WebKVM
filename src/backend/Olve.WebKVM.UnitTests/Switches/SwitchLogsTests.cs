using Microsoft.Extensions.Time.Testing;
using Olve.Utilities.Ids;
using Olve.WebKVM.Drivers;
using Olve.WebKVM.Switches;

namespace Olve.WebKVM.UnitTests.Switches;

public sealed class SwitchLogsTests
{
    private static readonly Id<KvmSwitch> Kvm = Id.New<KvmSwitch>();

    private readonly FakeTimeProvider _time = new();
    private readonly SwitchLogs _logs;

    public SwitchLogsTests() => _logs = TestSwitches.Logs(_time);

    private static KvmLogLine Line(long sequence, string boot = "0e3e") =>
        new(KvmLogSource.Serial, $"line {sequence}") { Boot = boot, Sequence = sequence };

    private IReadOnlyList<string> Texts(string? after = null) => [.. _logs.Read(Kvm, after).Lines.Select(l => l.Text)];

    [Test]
    public async Task Append_ALineTheXiaoSentAlready_IsNoNewLine()
    {
        _ = _logs.Append(Kvm, Line(1));
        _ = _logs.Append(Kvm, Line(2));

        await Assert.That(_logs.Append(Kvm, Line(2))).IsNull();
        await Assert.That(_logs.Append(Kvm, Line(1))).IsNull();
        await Assert.That(Texts()).IsEquivalentTo(["line 1", "line 2"]);
    }

    [Test]
    public async Task Append_AfterTheXiaoRestarted_KeepsItsLines()
    {
        _ = _logs.Append(Kvm, Line(5, "aaaa"));

        await Assert.That(_logs.Append(Kvm, Line(1, "bbbb"))).IsNotNull();
        await Assert.That(Texts().Count).IsEqualTo(2);
    }

    [Test]
    public async Task Append_UnnumberedLines_AreAlwaysNew()
    {
        _ = _logs.Append(Kvm, new KvmLogLine(KvmLogSource.Xiao, "Pressed input 2"));
        _ = _logs.Append(Kvm, new KvmLogLine(KvmLogSource.Xiao, "Pressed input 2"));

        await Assert.That(Texts().Count).IsEqualTo(2);
    }

    [Test]
    public async Task Append_HandsEachNewLineToTheHandlers_WithItsTime()
    {
        List<SwitchLogEntry> appended = [];
        _logs.OnAppended((_, entry) => appended.Add(entry));
        _time.Advance(TimeSpan.FromMinutes(1));

        var first = _logs.Append(Kvm, Line(1));
        _ = _logs.Append(Kvm, Line(1));

        await Assert.That(appended).IsEquivalentTo([first!]);
        await Assert.That(first!.ReceivedAt).IsEqualTo(_time.GetUtcNow());
    }

    [Test]
    public async Task Read_After_IsTheLinesAfterIt_AndComplete()
    {
        var first = _logs.Append(Kvm, Line(1))!;
        _ = _logs.Append(Kvm, Line(2));
        _ = _logs.Append(Kvm, Line(3));

        var read = _logs.Read(Kvm, first.Id);

        await Assert.That(read.Lines.Select(l => l.Text)).IsEquivalentTo(["line 2", "line 3"]);
        await Assert.That(read.Complete).IsTrue();
        await Assert.That(_logs.Read(Kvm, read.Lines[^1].Id).Lines.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("not-an-id")]
    [Arguments("00000000-1")]
    [Arguments("")]
    public async Task Read_AfterAnUnknownId_IsEverythingKept_AndNotComplete(string after)
    {
        _ = _logs.Append(Kvm, Line(1));

        var read = _logs.Read(Kvm, after);

        await Assert.That(read.Lines.Count).IsEqualTo(1);
        await Assert.That(read.Complete).IsFalse();
    }

    [Test]
    public async Task Read_AfterALineNoLongerKept_IsNotComplete()
    {
        var ids = Enumerable.Range(1, SwitchLogs.Capacity + 2).Select(i => _logs.Append(Kvm, Line(i))!.Id).ToList();

        await Assert.That(_logs.Read(Kvm, null).Lines.Count).IsEqualTo(SwitchLogs.Capacity);
        await Assert.That(_logs.Read(Kvm, ids[0]).Complete).IsFalse();
        await Assert.That(_logs.Read(Kvm, ids[1]).Complete).IsTrue();
        await Assert.That(_logs.Read(Kvm, ids[1]).Lines.Count).IsEqualTo(SwitchLogs.Capacity);
    }

    [Test]
    public async Task Forget_DropsTheLog()
    {
        _ = _logs.Append(Kvm, Line(1));

        _logs.Forget(Kvm);

        await Assert.That(Texts().Count).IsEqualTo(0);
        await Assert.That(_logs.Append(Kvm, Line(1))).IsNotNull();
    }
}
