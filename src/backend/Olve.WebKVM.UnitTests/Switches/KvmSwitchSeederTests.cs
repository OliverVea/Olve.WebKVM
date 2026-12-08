using Microsoft.Extensions.Logging.Abstractions;
using Olve.Utilities.Ids;
using Olve.Utilities.Stores;
using Olve.WebKVM.Drivers;
using Olve.WebKVM.Switches;

namespace Olve.WebKVM.UnitTests.Switches;

public class KvmSwitchSeederTests
{
    private static Task Seed(EntityStore<KvmSwitch> store, params KvmSwitchConfig[] switches) =>
        new KvmSwitchSeeder(store, new KvmSettings(KvmDriverKind.InMemory, switches), NullLogger<KvmSwitchSeeder>.Instance)
            .OnStartupAsync(CancellationToken.None);

    [Test]
    public async Task Seed_KnownKey_KeepsItsIdAndTakesTheConfig()
    {
        var stored = new KvmSwitch(Id.New<KvmSwitch>(), "kvm-1", "Old name", 4);
        var store = new EntityStore<KvmSwitch>([stored]);

        await Seed(store, new KvmSwitchConfig("kvm-1", "HDMI KVM 1", 2, null));

        var seeded = store.List().Single();
        await Assert.That(seeded.Id).IsEqualTo(stored.Id);
        await Assert.That(seeded.Name).IsEqualTo("HDMI KVM 1");
        await Assert.That(seeded.InputCount).IsEqualTo(2);
    }

    [Test]
    public async Task Seed_NewAndRemovedKeys_AddsAndRemoves()
    {
        var store = new EntityStore<KvmSwitch>([new KvmSwitch(Id.New<KvmSwitch>(), "gone", "Gone", 4)]);

        await Seed(store, new KvmSwitchConfig("kvm-1", "HDMI KVM 1", 4, null), new KvmSwitchConfig("usb-switch", "USB 3.0 switch", 4, null));

        await Assert.That(store.List().Select(s => s.Key).Order()).IsEquivalentTo(["kvm-1", "usb-switch"]);
    }
}
