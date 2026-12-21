namespace Cantio.Services;

/// <summary>Klucz publiczny wydań, którym musi być podpisana paczka aktualizacji Linuksa.</summary>
public static class UpdateKey
{
    /// <summary>
    /// KLUCZ PUBLICZNY wydań (SubjectPublicKeyInfo, base64). Pusty do kroku 6a-2, który wstawi
    /// prawdziwy klucz; klucz prywatny leży wyłącznie u właściciela w
    /// <c>%USERPROFILE%\.cantio\release-signing.key</c>, nigdy w repozytorium.
    /// Pusty albo niepoprawny klucz = KAŻDA paczka odrzucona (fail closed).
    /// </summary>
    public const string PublicKeyBase64 = "";
}
