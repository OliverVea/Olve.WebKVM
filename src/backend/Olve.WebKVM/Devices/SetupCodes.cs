using System.Security.Cryptography;

namespace Olve.WebKVM.Devices;

/// <summary>Setup codes: 8 characters of Crockford base32 (40 bits), shown as <c>XXXX-XXXX</c>.</summary>
public static class SetupCodes
{
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    public static string New() => new(RandomNumberGenerator.GetItems<char>(Alphabet, 8));

    public static string Format(string code) => $"{code[..4]}-{code[4..]}";

    /// <summary>The code as typed, ignoring case and dashes; null when it can't be one.</summary>
    public static string? Normalize(string typed)
    {
        var code = typed.Replace("-", string.Empty, StringComparison.Ordinal).Trim().ToUpperInvariant();
        return code.Length == 8 && code.All(Alphabet.Contains) ? code : null;
    }
}
