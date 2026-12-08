using Microsoft.Extensions.Configuration;
using Olve.WebKVM.Drivers;
using Olve.WebKVM.Switches;

namespace Olve.WebKVM.UnitTests.Switches;

public class KvmConfigurationTests
{
    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value)).Build();

    // Test values only.
    private static readonly (string, string)[] Credentials =
        [("Kvm:EspHome:Username", "webkvm"), ("Kvm:EspHome:Password", "test-password")];

    [Test]
    public async Task Read_SwitchSection_TakesItsKeyAndDefaults()
    {
        var settings = KvmConfiguration.Read(Config([("Kvm:Driver", "EspHome"), ("Kvm:Switches:kvm-1:Address", "http://kvm-1.invalid"), .. Credentials]));

        await Assert.That(settings.Driver).IsEqualTo(KvmDriverKind.EspHome);
        await Assert.That(settings.Switches.Single()).IsEqualTo(new KvmSwitchConfig("kvm-1", "kvm-1", 4, new Uri("http://kvm-1.invalid")));
        await Assert.That(settings.EspHome).IsNotNull();
    }

    [Test]
    public async Task Read_NoDriver_IsEspHome_WhichStopsWithoutItsCredentials()
    {
        var config = Config(("Kvm:Switches:kvm-1:Address", "http://kvm-1.invalid"));

        await Assert.That(() => KvmConfiguration.Read(config)).Throws<InvalidOperationException>()
            .WithMessage("Kvm:EspHome:Username and Kvm:EspHome:Password must be set for the EspHome driver (Kvm:Driver): user secrets locally, the chart's Secret when deployed.");
        await Assert.That(KvmConfiguration.Read(Config([("Kvm:Switches:kvm-1:Address", "http://kvm-1.invalid"), .. Credentials])).Driver)
            .IsEqualTo(KvmDriverKind.EspHome);
    }

    [Test]
    public async Task Read_EspHomeSwitchWithoutAddress_Throws()
    {
        var config = Config([("Kvm:Switches:kvm-1:Name", "HDMI KVM 1"), .. Credentials]);

        await Assert.That(() => KvmConfiguration.Read(config)).Throws<InvalidOperationException>()
            .WithMessage("Kvm:Switches:kvm-1:Address must be set: the EspHome driver (Kvm:Driver) reaches each switch's XIAO there.");
    }

    [Test]
    [Arguments("kvm-1.local")]
    [Arguments("ftp://kvm-1.local")]
    public async Task Read_AddressNotHttp_Throws(string address)
    {
        var config = Config([("Kvm:Switches:kvm-1:Address", address), .. Credentials]);

        await Assert.That(() => KvmConfiguration.Read(config)).Throws<InvalidOperationException>()
            .WithMessage("Kvm:Switches:kvm-1:Address must be an absolute http or https URL.");
    }

    [Test]
    public async Task Read_InMemory_NeedsNoAddressOrCredentials()
    {
        var settings = KvmConfiguration.Read(Config(("Kvm:Driver", "InMemory"), ("Kvm:Switches:kvm-1:Name", "HDMI KVM 1")));

        await Assert.That(settings.Driver).IsEqualTo(KvmDriverKind.InMemory);
        await Assert.That(settings.EspHome).IsNull();
    }

    [Test]
    public async Task Read_Credentials_NeverShowInTheSettings()
    {
        var settings = KvmConfiguration.Read(Config([("Kvm:Switches:kvm-1:Address", "http://kvm-1.invalid"), .. Credentials]));

        await Assert.That(settings.ToString()).DoesNotContain("test-password");
        await Assert.That(settings.ToString()).DoesNotContain("webkvm");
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
