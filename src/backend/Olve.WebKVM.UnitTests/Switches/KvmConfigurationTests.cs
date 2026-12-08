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
    public async Task Read_EspHome_TakesTheCredentials()
    {
        var settings = KvmConfiguration.Read(Config([("Kvm:Driver", "EspHome"), .. Credentials]));

        await Assert.That(settings.Driver).IsEqualTo(KvmDriverKind.EspHome);
        await Assert.That(settings.EspHome).IsNotNull();
    }

    [Test]
    public async Task Read_NoDriver_IsEspHome_WhichStopsWithoutItsCredentials()
    {
        await Assert.That(() => KvmConfiguration.Read(Config())).Throws<InvalidOperationException>()
            .WithMessage("Kvm:EspHome:Username and Kvm:EspHome:Password must be set for the EspHome driver (Kvm:Driver): user secrets locally, the chart's Secret when deployed.");
        await Assert.That(KvmConfiguration.Read(Config(Credentials)).Driver).IsEqualTo(KvmDriverKind.EspHome);
    }

    [Test]
    public async Task Read_InMemory_NeedsNoCredentials()
    {
        var settings = KvmConfiguration.Read(Config(("Kvm:Driver", "InMemory")));

        await Assert.That(settings.Driver).IsEqualTo(KvmDriverKind.InMemory);
        await Assert.That(settings.EspHome).IsNull();
    }

    [Test]
    public async Task Read_Credentials_NeverShowInTheSettings()
    {
        var settings = KvmConfiguration.Read(Config(Credentials));

        await Assert.That(settings.ToString()).DoesNotContain("test-password");
        await Assert.That(settings.ToString()).DoesNotContain("webkvm");
    }
}
