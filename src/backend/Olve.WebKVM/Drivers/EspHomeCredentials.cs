using System.Net.Http.Headers;
using System.Text;

namespace Olve.WebKVM.Drivers;

/// <summary>
/// The Basic auth of the XIAOs' ESPHome web servers (<c>Kvm:EspHome:Username</c>, <c>Kvm:EspHome:Password</c>), one
/// pair for every XIAO. Only the encoded header is kept, and <see cref="ToString"/> shows neither value.
/// </summary>
public sealed class EspHomeCredentials(string username, string password)
{
    private readonly string _encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}"));

    /// <summary>The <c>Authorization</c> header for a request to a XIAO.</summary>
    public AuthenticationHeaderValue Header() => new("Basic", _encoded);

    public override string ToString() => $"{nameof(EspHomeCredentials)} {{ hidden }}";
}
