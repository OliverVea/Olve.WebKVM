using Microsoft.Extensions.Configuration;
using Olve.WebKVM.Drivers;
using Olve.WebKVM.Switches;

namespace Olve.WebKVM.UnitTests.Switches;

public class KvmConfigurationTests
{
    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value)).Build();

    [Test]
    public async Task Read_SwitchSection_TakesItsKeyAndDefaults()
    {
        var settings = KvmConfiguration.Read(Config(
            ("Kvm:Driver", "EspHome"),
            ("Kvm:Switches:kvm-1:Address", "http://kvm-1.invalid")));

        await Assert.That(settings.Driver).IsEqualTo(KvmDriverKind.EspHome);
        await Assert.That(settings.Switches.Single()).IsEqualTo(new KvmSwitchConfig("kvm-1", "kvm-1", 4, new Uri("http://kvm-1.invalid")));
    }

    [Test]
    public async Task Read_NoKvmSection_InMemoryWithNoSwitches()
    {
        var settings = KvmConfiguration.Read(Config());

        await Assert.That(settings.Driver).IsEqualTo(KvmDriverKind.InMemory);
        await Assert.That(settings.Switches).IsEmpty();
    }

    [Test]
    [Arguments("0")]
    [Arguments("5")]
    public async Task Read_InputsOutOfRange_Throws(string inputs)
    {
        var config = Config(("Kvm:Switches:kvm-1:Inputs", inputs));

        await Assert.That(() => KvmConfiguration.Read(config)).Throws<InvalidOperationException>()
            .WithMessage($"Kvm:Switches:kvm-1:Inputs must be 1 to 4, not {inputs}.");
    }
}
