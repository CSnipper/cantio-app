namespace Cantio.Services;

/// <summary>Klucz publiczny wydań, którym musi być podpisana paczka aktualizacji Linuksa.</summary>
public static class UpdateKey
{
    /// <summary>
    /// KLUCZ PUBLICZNY wydań (SubjectPublicKeyInfo, base64), wstawiony w kroku 6a-2 z `LicenseGen --klucz-wydan`;
    /// klucz prywatny leży wyłącznie u właściciela w
    /// <c>%USERPROFILE%\.cantio\release-signing.key</c>, nigdy w repozytorium.
    /// Pusty albo niepoprawny klucz = KAŻDA paczka odrzucona (fail closed).
    /// </summary>
    public const string PublicKeyBase64 =
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE9GGVBrXBxWv/kdw9BuW3M4l+9pAOABalrFwBaT0D+IQrT08IZZMljMK+Bz1+E4HsOqwrF5qqczOP5xQJA3fNdw==";
}
