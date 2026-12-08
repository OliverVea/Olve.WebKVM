using Olve.Results.TUnit;
using Olve.Utilities.Ids;
using Olve.WebKVM.Drivers;
using Olve.WebKVM.Switches;

namespace Olve.WebKVM.UnitTests.Drivers;

public class UnconfiguredEspHomeDriverTests
{
    private static readonly KvmSwitch Kvm = new(Id.New<KvmSwitch>(), "kvm-poc", "KVM PoC", 4, new EspHomeConnection(new Uri("http://kvm-poc.local")), ReadsState: true);

    private readonly UnconfiguredEspHomeDriver _driver = new();

    [Test]
    public async Task SetInput_Fails_NamingTheMissingCredentials()
    {
        var result = await _driver.SetInputAsync(Kvm, 2, CancellationToken.None);

        await Assert.That(result).Failed();
        await Assert.That(result.Problems!.Single().FormattedMessage)
            .IsEqualTo("Switch 'kvm-poc': no ESPHome credentials are configured (Kvm:EspHome:Username, Kvm:EspHome:Password).");
    }

    [Test]
    public async Task StreamEvents_EndsAtOnce_NamingTheMissingCredentials()
    {
        await Assert.That(async () =>
            {
                await foreach (var _ in _driver.StreamEventsAsync(Kvm, CancellationToken.None))
                {
                }
            })
            .Throws<InvalidOperationException>()
            .WithMessage("Switch 'kvm-poc': no ESPHome credentials are configured (Kvm:EspHome:Username, Kvm:EspHome:Password).");
    }
}
