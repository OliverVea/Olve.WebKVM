using System.Text;
using Olve.Utilities.Ids;
using Olve.WebKVM.Devices;
using Olve.WebKVM.Machines;
using Olve.WebKVM.Profiles;
using Olve.WebKVM.Requests;
using Olve.WebKVM.Switches;
using Olve.WebKVM.Targets;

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

    [Test]
    public async Task Snapshots_KeepTheLabels_AndOneFromBeforeLabelsHasNone()
    {
        var id = Guid.NewGuid();
        var old = $$"""[{"Id":"{{id}}","Key":"desk-kvm","Name":"Desk KVM","InputCount":4,"Connection":{"kind":"esphome","Address":"http://192.0.2.10"},"ReadsState":true}]""";
        IReadOnlyList<KvmSwitch> labelled = [TestSwitches.Kvm() with { Labels = [new InputLabel(1, "Workstation"), new InputLabel(3, "Mini PC")] }];

        var read = SwitchSnapshots.Read(SwitchSnapshots.Write(labelled))!;

        await Assert.That(read).IsEquivalentTo(labelled);
        await Assert.That(read.Single().LabelOf(3)).IsEqualTo("Mini PC");
        await Assert.That(SwitchSnapshots.Read(Encoding.UTF8.GetBytes(old))!.Single().Labels.Count).IsEqualTo(0);
    }

    [Test]
    public async Task MachineAndProfileSnapshots_WriteAndRead()
    {
        var kvm = Id.New<KvmSwitch>();
        IReadOnlyList<Machine> machines = [new(Id.New<Machine>(), "Laptop", [new SwitchTarget(kvm, 2)]), new(Id.New<Machine>(), "Gone", [])];
        IReadOnlyList<Profile> profiles = [new(Id.New<Profile>(), "Work", [new SwitchTarget(kvm, 1), new SwitchTarget(Id.New<KvmSwitch>(), 3)])];

        await Assert.That(TargetSnapshots.ReadMachines(TargetSnapshots.Write(machines))!).IsEquivalentTo(machines, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(TargetSnapshots.ReadProfiles(TargetSnapshots.Write(profiles))!).IsEquivalentTo(profiles);
    }
}
