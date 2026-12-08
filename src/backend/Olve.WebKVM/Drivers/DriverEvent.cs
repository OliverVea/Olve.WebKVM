namespace Olve.WebKVM.Drivers;

/// <summary>
/// Something a switch's XIAO reported: <see cref="XiaoConnected"/>, <see cref="KvmStateChanged"/> or
/// <see cref="KvmLogLine"/>.
/// </summary>
public abstract record DriverEvent;
