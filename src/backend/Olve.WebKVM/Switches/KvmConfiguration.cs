using Olve.WebKVM.Drivers;

namespace Olve.WebKVM.Switches;

public static class KvmConfiguration
{
    private const int MaxInputs = 4;

    /// <summary>
    /// Reads <c>Kvm:Driver</c> (<see cref="KvmDriverKind.EspHome"/> unless set), every <c>Kvm:Switches:&lt;key&gt;</c>
    /// (<c>Name</c>, <c>Inputs</c>, <c>Address</c>) and, for the ESPHome driver, <c>Kvm:EspHome</c>. A malformed switch,
    /// or the ESPHome driver without an address or its credentials, stops startup: it never falls back to another driver.
    /// </summary>
    public static KvmSettings Read(IConfiguration configuration)
    {
        var driver = configuration.GetValue("Kvm:Driver", KvmDriverKind.EspHome);
        IReadOnlyList<KvmSwitchConfig> switches = [.. configuration.GetSection("Kvm:Switches").GetChildren().Select(ReadSwitch)];
        return driver == KvmDriverKind.EspHome
            ? new KvmSettings(driver, switches, ReadEspHome(configuration, switches))
            : new KvmSettings(driver, switches);
    }

    private static KvmSwitchConfig ReadSwitch(IConfigurationSection section)
    {
        var inputs = section.GetValue("Inputs", MaxInputs);
        if (inputs is < 1 or > MaxInputs)
        {
            throw new InvalidOperationException($"Kvm:Switches:{section.Key}:Inputs must be 1 to {MaxInputs}, not {inputs}.");
        }

        Uri? address = null;
        if (section.GetValue<string>("Address") is { Length: > 0 } text
            && (!Uri.TryCreate(text, UriKind.Absolute, out address) || address.Scheme is not ("http" or "https")))
        {
            throw new InvalidOperationException($"Kvm:Switches:{section.Key}:Address must be an absolute http or https URL.");
        }

        return new KvmSwitchConfig(section.Key, section.GetValue<string>("Name") ?? section.Key, inputs, address);
    }

    // The messages name the keys, never their values.
    private static EspHomeCredentials ReadEspHome(IConfiguration configuration, IReadOnlyList<KvmSwitchConfig> switches)
    {
        if (switches.FirstOrDefault(s => s.Address is null) is { } missing)
        {
            throw new InvalidOperationException(
                $"Kvm:Switches:{missing.Key}:Address must be set: the EspHome driver (Kvm:Driver) reaches each switch's XIAO there.");
        }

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
