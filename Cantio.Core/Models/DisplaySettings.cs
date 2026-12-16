using Cantio.Models;

namespace Cantio.Services;

public class DisplaySettings
{
    public string FontFamily { get; set; } = "Segoe UI";
    public double FontSize { get; set; } = 36;
    public bool FontBold { get; set; } = false;
    public double LineHeightMultiplier { get; set; } = 1.35;
    public string TextAlign { get; set; } = "center";
    public string TextColor { get; set; } = "#FFFFFF";
    public bool ShadowEnabled { get; set; } = true;
    public double ShadowBlur { get; set; } = 8;
    public double ShadowDepth { get; set; } = 2;
    public double ShadowOpacity { get; set; } = 0.8;
    public string BackgroundColor { get; set; } = "#000000";
    public string? BackgroundImagePath { get; set; }
    public double BackgroundImageOpacity { get; set; } = 1.0;
    public string TextPosition { get; set; } = "center";
    // Marginesy osobno dla każdej strony (klucze text_margin_top/bottom/left/right).
    public double TextMarginTop { get; set; } = 60;
    public double TextMarginBottom { get; set; } = 60;
    public double TextMarginLeft { get; set; } = 80;
    public double TextMarginRight { get; set; } = 80;
    public bool GradientEnabled { get; set; } = false;
    public string GradientType { get; set; } = "linear";
    public string GradientColor1 { get; set; } = "#000000";
    public string GradientColor2 { get; set; } = "#1a1a2e";
    public double GradientAngle { get; set; } = 180;
    public List<TextFormatTag> TextTags { get; set; } = [];
    public bool FontAutoFit { get; set; } = true;
    /// <summary>
    /// Zakres auto-dopasowania czcionki (klucz <c>font_fit_scope</c>). Liczy się WYŁĄCZNIE gdy
    /// <see cref="FontAutoFit"/> = true; przy stałej wielkości nie ma czego wyrównywać.
    /// </summary>
    public FontFitScope FontFitScope { get; set; } = FontFitScope.Song;
    public int PsalmCategoryId { get; set; } = 0; // 0 = wyłączone

    /// <summary>
    /// Klucz <c>psalm_full_text</c>: pieśń z kategorii psalmów wyświetlana jak zwykła pieśń (wszystkie zwrotki),
    /// nie tylko refren. <see cref="PsalmCategoryId"/> zostaje (przycisk „Psalm dnia"). Domyślnie wyłączone.
    /// </summary>
    public bool PsalmFullText { get; set; } = false;

    /// <summary>
    /// Rozmiar refrenu/aklamacji psalmu w % <see cref="FontSize"/> (klucz <c>psalm_refrain_scale</c>,
    /// 100–300). To SUFIT — za długi refren maleje, aż zmieści się na jednym slajdzie (<see cref="PsalmRefrain"/>).
    /// </summary>
    public int PsalmRefrainScale { get; set; } = PsalmRefrain.DefaultScale;

    /// <summary>Kolor wygaszonego ekranu (klucz <c>blank_color</c>).</summary>
    public string BlankColor { get; set; } = "#000000";

    /// <summary>
    /// Obrazek wygaszonego ekranu (klucz <c>blank_image_path</c>), <c>null</c> = sam kolor.
    /// Ścieżka jest WZGLĘDNA (<c>ImageStorage.Import</c>) — do wyświetlenia zawsze
    /// <c>ImageStorage.Resolve</c>.
    /// </summary>
    public string? BlankImagePath { get; set; }
}