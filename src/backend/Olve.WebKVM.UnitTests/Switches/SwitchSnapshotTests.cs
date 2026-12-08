using System.Text;
using Olve.Utilities.Ids;
using Olve.WebKVM.Devices;
using Olve.WebKVM.Switches;

namespace Olve.WebKVM.UnitTests.Switches;

public sealed class SwitchSnapshotTests
{
    [Test]
    public async Task ASnapshotFromBeforeConnections_ReadsEachAddressAsAnEspHomeConnection()
    {
        var id = Guid.NewGuid();
        var old = $$"""[{"Id":"{{id}}","Key":"desk-kvm","Name":"Desk KVM","InputCount":4,"Address":"http://192.0.2.10","ReadsState":true}]""";

        var read = SwitchSnapshots.Read(Encoding.UTF8.GetBytes(old))!;

        await Assert.That(read.Single().Key).IsEqualTo("desk-kvm");
        await Assert.That(read.Single().Connection).IsEqualTo(new EspHomeConnection(new Uri("http://192.0.2.10")));
        await Assert.That(read.Single().ReadsState).IsTrue();
    }

    [Test]
    public async Task Snapshots_WriteAndReadBothKinds()
    {
        IReadOnlyList<KvmSwitch> switches =
        [
            TestSwitches.Kvm("kvm-1"),
            new(Id.New<KvmSwitch>(), "kvm-2", "Device KVM", 2, new DeviceConnection(Id.New<Device>()), false),
        ];

        var read = SwitchSnapshots.Read(SwitchSnapshots.Write(switches))!;

        await Assert.That(read).IsEquivalentTo(switches, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }
}
