using Olve.WebKVM.Drivers;

namespace Olve.WebKVM.Switches;

public static class KvmConfiguration
{
    /// <summary>
    /// Reads <c>Kvm:Driver</c> (<see cref="KvmDriverKind.EspHome"/> unless set) and, for the ESPHome driver,
    /// <c>Kvm:EspHome</c>; for the in-memory driver, <c>Kvm:InMemory:Simulate</c>. The ESPHome driver without its
    /// credentials stops startup: it never falls back to another driver.
    /// </summary>
    public static KvmSettings Read(IConfiguration configuration)
    {
        var driver = configuration.GetValue("Kvm:Driver", KvmDriverKind.EspHome);
        return driver == KvmDriverKind.EspHome
            ? new KvmSettings(driver, ReadEspHome(configuration))
            : new KvmSettings(driver) { Simulate = configuration.GetValue("Kvm:InMemory:Simulate", false) };
    }

    // The message names the keys, never their values.
    private static EspHomeCredentials ReadEspHome(IConfiguration configuration)
    {
        var username = configuration["Kvm:EspHome:Username"];
        var password = configuration["Kvm:EspHome:Password"];
        if (string.IsNullOrEmpty(username) || string.IsNullOrEmpty(password))
        {
            throw new InvalidOperationException(
                "Kvm:EspHome:Username and Kvm:EspHome:Password must be set for the EspHome driver (Kvm:Driver): "
                + "user secrets locally, the chart's Secret when deployed.");
        }

        return new EspHomeCredentials(username, password);
    }
}
