namespace Olve.WebKVM.Devices;

/// <summary>What a setup's key exchange gives both sides: the 6-digit confirmation code and the key that seals the credential.</summary>
public sealed record SetupDerivation(string ConfirmationCode, byte[] SealingKey);
