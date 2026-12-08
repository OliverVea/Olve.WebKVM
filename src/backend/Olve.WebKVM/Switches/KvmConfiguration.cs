using Olve.WebKVM.Drivers;

namespace Olve.WebKVM.Switches;

public static class KvmConfiguration
{
    private const int MaxInputs = 4;

    /// <summary>
    /// Reads <c>Kvm:Driver</c> and every <c>Kvm:Switches:&lt;key&gt;</c> (<c>Name</c>, <c>Inputs</c>,
    /// <c>Address</c>). A malformed switch stops startup.
    /// </summary>
    public static KvmSettings Read(IConfiguration configuration) =>
        new(
            configuration.GetValue("Kvm:Driver", KvmDriverKind.InMemory),
            [.. configuration.GetSection("Kvm:Switches").GetChildren().Select(ReadSwitch)]);

    private static KvmSwitchConfig ReadSwitch(IConfigurationSection section)
    {
        var inputs = section.GetValue("Inputs", MaxInputs);
        if (inputs is < 1 or > MaxInputs)
        {
            throw new InvalidOperationException($"Kvm:Switches:{section.Key}:Inputs must be 1 to {MaxInputs}, not {inputs}.");
        }

        Uri? address = null;
        if (section.GetValue<string>("Address") is { Length: > 0 } text && !Uri.TryCreate(text, UriKind.Absolute, out address))
        {
            throw new InvalidOperationException($"Kvm:Switches:{section.Key}:Address must be an absolute URL.");
        }

        return new KvmSwitchConfig(section.Key, section.GetValue<string>("Name") ?? section.Key, inputs, address);
    }
}
