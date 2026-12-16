using System.Globalization;
using System.Text.RegularExpressions;

namespace Cantio.Services;

/// <summary>
/// Tekst mnożnika w polu liczbowym („×1.35"). Wpisany ręcznie bywa z „×", z przecinkiem albo kropką, a kultura
/// bindingu WPF nie zawsze zna oba zapisy — wyciągamy pierwszą liczbę i czytamy ją niezależnie od kultury.
/// </summary>
public static partial class MultiplierText
{
    [GeneratedRegex(@"-?\d*[.,]?\d+")]
    private static partial Regex NumberRx();

    public static bool TryParse(string? text, out double value)
    {
        value = 0;
        var m = NumberRx().Match(text ?? "");
        return m.Success && double.TryParse(m.Value.Replace(',', '.'),
            NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }

    public static string Format(double value) => "×" + value.ToString("F2", CultureInfo.InvariantCulture);
}
