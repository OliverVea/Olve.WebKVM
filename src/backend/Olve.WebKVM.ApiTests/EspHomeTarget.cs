namespace Olve.WebKVM.ApiTests;

/// <summary>
/// The service on the ESPHome driver, for <see cref="EspHomeTests"/>: in process with <see cref="FakeXiao"/>'s
/// credentials, or in base-URL mode the server <c>API_ESPHOME_BASE_URL</c> names, which must run <c>Kvm:Driver</c>
/// <c>EspHome</c> with those credentials and reach this machine's 127.0.0.1 (<c>tools/api-image.sh</c> starts one).
/// Without it the tests skip. Never point it at a deployment: its driver would send the real XIAOs' credentials to
/// the fake.
/// </summary>
public sealed class EspHomeTarget() : ApiTarget(espHome: true)
{
    public void SkipUnlessAvailable() =>
        Skip.Unless(IsAvailable, $"Needs a service on the ESPHome driver: runs in process, or with {EspHomeBaseUrlVariable}.");
}
