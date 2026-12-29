namespace Cantio.Services;

/// <summary>Adres w kodzie QR parowania (Windows i Linux).</summary>
public static class PairingUrl
{
    /// <summary><paramref name="baseUrl"/> to <c>http://ip:port</c>; PIN dokładany tylko, gdy wymagany i ma 4 cyfry.</summary>
    public static string Build(string baseUrl, string pin, bool requirePin) =>
        requirePin && pin.Length == 4 && pin.All(char.IsAsciiDigit) ? $"{baseUrl}/?pin={pin}" : baseUrl;
}
