namespace Olve.WebKVM.Drivers;

/// <summary>A switch's power state as its XIAO reports it.</summary>
public enum KvmPower
{
    /// <summary>Powered on, its controller still booting (about 3 s); it takes no presses yet.</summary>
    Starting,

    /// <summary>Running; the active input is known.</summary>
    On,

    /// <summary>The XIAO answers, the switch has no power.</summary>
    Off,
}
