using System.Text.Json.Serialization;

namespace Olve.WebKVM.Switches;

/// <summary>
/// How the service reaches a switch's XIAO, which depends on its firmware: <see cref="EspHomeConnection"/> (typed in)
/// or <see cref="DeviceConnection"/> (made by device setup). It picks the switch's driver.
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(EspHomeConnection), "esphome")]
[JsonDerivedType(typeof(DeviceConnection), "device")]
public abstract record SwitchConnection;
