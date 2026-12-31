using System.IO;
using System.Text.Json;
using Cantio.Helpers;
using Cantio.Models;
using Cantio.Services;
using SkiaSharp;

namespace Cantio.Linux;

/// <summary>Czyste reguły zakładki WYGLĄD, bez Avalonii (testuje je harness).</summary>
internal static class AppearanceRules
{
    private const long MaxImageBytes = 30 * 1024 * 1024;
    private const int MaxImageSide = 8192;

    /// <summary>Pola zakładki pod kluczami <c>set_display_settings</c>. Rozmycia cienia nie ma: Linux go nie rysuje.</summary>
    public static Dictionary<string, object> Values(DisplaySettings s) => new()
    {
        ["font_family"] = s.FontFamily,
        ["font_size"] = s.FontSize,
        ["font_bold"] = s.FontBold,
        ["font_auto_fit"] = s.FontAutoFit,
        [SlideFontFit.SettingKey] = SlideFontFit.ToSetting(s.FontFitScope),
        ["line_height"] = s.LineHeightMultiplier,
        ["text_align"] = s.TextAlign,
        ["text_position"] = s.TextPosition,
        [PsalmRefrain.SettingKey] = s.PsalmRefrainScale,
        ["text_color"] = s.TextColor,
        ["shadow_enabled"] = s.ShadowEnabled,
        ["shadow_depth"] = s.ShadowDepth,
        ["shadow_opacity"] = s.ShadowOpacity,
        ["bg_color"] = s.BackgroundColor,
        ["bg_image"] = s.BackgroundImagePath ?? "",
        ["bg_image_opacity"] = s.BackgroundImageOpacity,
        ["bg_gradient_enabled"] = s.GradientEnabled,
        ["bg_gradient_type"] = s.GradientType,
        ["bg_gradient_color1"] = s.GradientColor1,
        ["bg_gradient_color2"] = s.GradientColor2,
        ["bg_gradient_angle"] = s.GradientAngle,
        ["text_margin_top"] = s.TextMarginTop,
        ["text_margin_bottom"] = s.TextMarginBottom,
        ["text_margin_left"] = s.TextMarginLeft,
        ["text_margin_right"] = s.TextMarginRight,
        ["blank_color"] = s.BlankColor,
        ["blank_image_path"] = s.BlankImagePath ?? "",
    };

    /// <summary>
    /// Tylko to, co użytkownik zmienił względem wczytanych: walidacja jest „wszystko albo nic” (czcionka z Windows,
    /// brakujący obrazek), a niezmienione klucze nie mogą cofać zmian z telefonu.
    /// </summary>
    public static Dictionary<string, object> Changes(DisplaySettings loaded, DisplaySettings draft)
    {
        var before = Values(loaded);
        return Values(draft).Where(kv => !kv.Value.Equals(before[kv.Key])).ToDictionary(kv => kv.Key, kv => kv.Value);
    }

    public static string Json(Dictionary<string, object> changes) =>
        JsonSerializer.Serialize(new { type = PilotDisplaySettings.SetCommand, settings = changes });

    public static bool TagsChanged(List<TextFormatTag> loaded, List<TextFormatTag> draft) =>
        JsonSerializer.Serialize(loaded) != JsonSerializer.Serialize(draft);

    /// <summary>Wartości domyślne jak RESETUJ w Windows (wygaszony ekran, tagi i kategoria psalmu zostają); czcionka = Lato.</summary>
    public static void Reset(DisplaySettings s)
    {
        s.FontFamily = "Lato"; s.FontSize = 36; s.FontBold = false;
        s.FontAutoFit = true; s.FontFitScope = FontFitScope.Song;
        s.TextAlign = "center"; s.TextPosition = "center"; s.LineHeightMultiplier = 1.35;
        s.PsalmRefrainScale = PsalmRefrain.DefaultScale;
        s.TextColor = "#FFFFFF";
        s.ShadowEnabled = true; s.ShadowDepth = 2; s.ShadowOpacity = 0.8;
        s.BackgroundColor = "#000000"; s.BackgroundImagePath = null; s.BackgroundImageOpacity = 1.0;
        s.GradientEnabled = false; s.GradientType = "linear"; s.GradientColor1 = "#000000"; s.GradientColor2 = "#1a1a2e";
        s.GradientAngle = 180;
        s.TextMarginTop = 60; s.TextMarginBottom = 60; s.TextMarginLeft = 80; s.TextMarginRight = 80;
    }

    public static string FontLabel(string name) =>
        FontCatalog.IsEmbedded(name) ? name : $"{name} (na Linuksie: Lato)";

    public static string Refusal(string? ack)
    {
        if (ack != null)
        {
            using var doc = JsonDocument.Parse(ack);
            var key = doc.RootElement.TryGetProperty("key", out var k) ? k.GetString() : null;
            if (key == "bg_image") return "Nie zapisano: pliku obrazu tła już nie ma. Wybierz go ponownie.";
            if (key == "blank_image_path") return "Nie zapisano: pliku obrazka wygaszonego ekranu już nie ma. Wybierz go ponownie.";
        }
        return SettingsRules.Refusal(ack);
    }

    /// <summary>
    /// Kopia obrazka (pendrive jest niezaufany) do danych programu; wołać poza wątkiem UI.
    /// <c>Stored</c> = ścieżka z <see cref="ImageStorage"/>; przy błędzie null i komunikat.
    /// </summary>
    public static (string? Stored, string? Error) ImportImage(string source)
    {
        string? copy = null;
        void DeleteCopy()
        {
            if (copy != null && Path.GetFullPath(copy) != Path.GetFullPath(source)) File.Delete(copy);
        }
        try
        {
            // '\' w nazwie (możliwe na ext4) ImageStorage.Resolve wziąłby za separator katalogów
            if (!OperatingSystem.IsWindows() && Path.GetFileName(source).Contains('\\'))
                return (null, "Zmień nazwę pliku: nie może zawierać znaku „\\”.");
            if (new FileInfo(source).Length > MaxImageBytes) return (null, "Obraz jest za duży (ponad 30 MB).");
            var stored = ImageStorage.Import(source);
            copy = ImageStorage.Resolve(stored);
            var error = CheckImage(copy);
            if (error == null) return (stored, null);
            DeleteCopy();
            return (null, error);
        }
        catch (Exception ex)
        {
            AppLog.Write("Linux", $"Import obrazka: {ex.GetType().Name}");
            try { DeleteCopy(); } catch { }
            return (null, "Nie udało się skopiować obrazu (szczegóły w logu).");
        }
    }

    private static string? CheckImage(string path)
    {
        const string Unreadable = "To nie jest obraz, który da się odczytać.";
        using var codec = SKCodec.Create(path);
        if (codec == null) return Unreadable;
        var info = codec.Info;
        // Rozmiar z nagłówka PRZED dekodowaniem: mały plik potrafi rozpakować się do gigabajtów
        if (info.Width > MaxImageSide || info.Height > MaxImageSide) return "Obraz ma za duże wymiary (ponad 8192 pikseli).";
        using var bitmap = new SKBitmap(new SKImageInfo(info.Width, info.Height, SKColorType.Rgba8888, SKAlphaType.Premul));
        return codec.GetPixels(bitmap.Info, bitmap.GetPixels()) == SKCodecResult.Success ? null : Unreadable;
    }
}
