namespace Olve.WebKVM.Drivers;

/// <summary>A switch's state: its power, and the active input (from 1) while it is on.</summary>
public sealed record KvmState(KvmPower Power, int? ActiveInput);
