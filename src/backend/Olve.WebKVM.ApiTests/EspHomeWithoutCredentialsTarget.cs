namespace Olve.WebKVM.ApiTests;

/// <summary>
/// The service on the ESPHome driver without <c>Kvm:EspHome</c> credentials, as a deployment without the chart's
/// optional Secret runs it, for <see cref="EspHomeWithoutCredentialsTests"/>. In process only: no base-URL target
/// is started that way, so in base-URL mode the tests skip.
/// </summary>
public sealed class EspHomeWithoutCredentialsTarget() : ApiTarget(espHome: true, espHomeCredentials: false)
{
    public void SkipUnlessInProcess() =>
        Skip.Unless(IsInProcess, "Needs the service in process: no base-URL target runs the ESPHome driver without credentials.");
}
