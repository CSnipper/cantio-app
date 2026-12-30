using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.TextFormatting;
using Avalonia.Threading;
using Cantio.Helpers;
using Cantio.Services;

namespace Cantio.Linux;

/// <summary>
/// Cała projekcja w jednym <see cref="Render"/>: tło, tekst, obrazek, wygaszenie, komunikat. Tekst rysuje
/// ten sam <see cref="AvaloniaTextMeasurer.Layout"/>, którym liczony jest podział, w szerokości
/// <c>Bounds.Width - MarginLeft - MarginRight</c> — obszar pomiaru = obszar rysowania. Tylko wątek UI.
/// </summary>
internal sealed class ProjectionCanvas : Control
{
    private ProjectionSession? _session;
    private DisplaySettings _settings = new();
    private string? _overlay;
    private string? _notice;
    private readonly Dictionary<string, Bitmap?> _bitmaps = new();

    /// <summary>Rozmiar obszaru rysowania się zmienił (DIP) — sesja ma przebudować slajdy.</summary>
    public event Action<Size>? Resized;

    private ProjectorFrame? _sample;   // tryb podglądu (WYGLĄD): przykładowa ramka i podane ustawienia zamiast sesji
    private bool _sampleBlanked;

    /// <summary>Podgląd szkicu wyglądu: bez sesji, komunikatów i PIN-u.</summary>
    public void ShowSample(DisplaySettings settings, ProjectorFrame sample, bool blanked)
    {
        (_settings, _sample, _sampleBlanked) = (settings, sample, blanked);
        InvalidateVisual();
    }

    public void Attach(ProjectionSession session, DatabaseService db)
    {
        _session = session;
        _settings = db.GetSettings();
        session.ProjectionChanged += () =>
        {
            try { _settings = db.GetSettings(); } catch (Exception ex) { AppLog.Write("Linux", $"Ustawienia wyglądu: {ex.Message}"); }
            InvalidateVisual();
        };
        InvalidateVisual();
    }

    /// <summary>Komunikat (błąd startu, parowanie) — rysowany na wygaszonym ekranie albo, bez sesji, na czerni; null = brak.</summary>
    public void SetOverlay(string? text)
    {
        _overlay = text;
        InvalidateVisual();
    }

    /// <summary>
    /// Komunikat aktualizacji: gdy nic nie jest pokazywane — na środku (zamiast <see cref="SetOverlay"/>), inaczej
    /// mały napis w rogu, żeby nie zasłaniać tekstu; null = brak.
    /// </summary>
    public void SetNotice(string? text)
    {
        _notice = text;
        InvalidateVisual();
    }

    public string? Notice => _notice;

    protected override Size ArrangeOverride(Size finalSize)
    {
        Dispatcher.UIThread.Post(() => Resized?.Invoke(finalSize)); // nie zmieniamy stanu sesji w środku układu
        return base.ArrangeOverride(finalSize);
    }

    public override void Render(DrawingContext ctx)
    {
        DrawScreen(ctx);
        if (_notice != null && _session != null && !UpdateOffers.NothingShown(_session.ScreenBlanked, _session.Frame))
            DrawCorner(ctx, new Rect(Bounds.Size), _notice);
    }

    private void DrawScreen(DrawingContext ctx)
    {
        var area = new Rect(Bounds.Size);
        using var _ = ctx.PushClip(area);
        var s = _settings;
        var session = _session;

        if (session == null && _sample == null)
        {
            ctx.FillRectangle(Brushes.Black, area);
            DrawOverlay(ctx, area);
            return;
        }

        if (_sample != null ? _sampleBlanked : session!.ScreenBlanked)
        {
            ctx.FillRectangle(Solid(s.BlankColor, Colors.Black), area);
            DrawImage(ctx, area, s.BlankImagePath, 1, fill: true);
            DrawOverlay(ctx, area);
            return;
        }

        var frame = _sample ?? session!.Frame;
        if (frame is { IsImage: true })
        {
            ctx.FillRectangle(Brushes.Black, area);
            DrawImage(ctx, area, frame.ImagePath, 1, fill: false);
            return;
        }

        ctx.FillRectangle(Background(s, area), area);
        DrawImage(ctx, area, frame?.BackgroundImagePath ?? s.BackgroundImagePath, s.BackgroundImageOpacity, fill: true);
        if (frame != null && frame.Text.Length > 0) DrawText(ctx, area, frame, s);
        if (frame == null && _notice != null) DrawOverlay(ctx, area);
    }

    private static void DrawCorner(DrawingContext ctx, Rect area, string text)
    {
        double size = Math.Max(12, area.Height / 45);
        var layout = new TextLayout(text, new Typeface(LinuxFonts.Resolve("Lato")), size, Brushes.White,
            TextAlignment.Left, TextWrapping.Wrap, maxWidth: area.Width * 0.45);
        var box = new Rect(area.Width - layout.Width - size * 2, area.Height - layout.Height - size * 1.5, layout.Width + size, layout.Height + size / 2);
        ctx.FillRectangle(new SolidColorBrush(Colors.Black, 0.7), box);
        layout.Draw(ctx, box.Position + new Point(size / 2, size / 4));
    }

    private void DrawText(DrawingContext ctx, Rect area, ProjectorFrame frame, DisplaySettings s)
    {
        var align = s.TextAlign switch { "left" => TextAlignment.Left, "right" => TextAlignment.Right, _ => TextAlignment.Center };
        double width = Math.Max(1, area.Width - s.TextMarginLeft - s.TextMarginRight);

        TextLayout make(IBrush brush) => AvaloniaTextMeasurer.Layout(
            frame.Text, s.FontFamily, s.FontBold, frame.FontSize, s.LineHeightMultiplier, width, brush, align, wrap: true);

        var layout = make(Solid(s.TextColor, Colors.White));
        double y = s.TextPosition switch
        {
            "top" => s.TextMarginTop,
            "bottom" => area.Height - s.TextMarginBottom - layout.Height,
            _ => s.TextMarginTop + (area.Height - s.TextMarginTop - s.TextMarginBottom - layout.Height) / 2,
        };
        var origin = new Point(s.TextMarginLeft, y);

        if (s.ShadowEnabled && s.ShadowDepth > 0 && s.ShadowOpacity > 0)
        {
            // Cień bez rozmycia (prosty i tani na słabym GPU): ten sam tekst czarny, przesunięty jak w WPF (315°).
            double d = s.ShadowDepth * 0.7071;
            var shadow = make(new SolidColorBrush(Colors.Black, Math.Clamp(s.ShadowOpacity, 0, 1)));
            shadow.Draw(ctx, origin + new Point(d, d));
        }
        layout.Draw(ctx, origin);
    }

    private void DrawOverlay(DrawingContext ctx, Rect area)
    {
        var text = _notice ?? _overlay;
        if (string.IsNullOrEmpty(text)) return;
        double size = Math.Max(18, Math.Min(area.Height / 18, area.Width / 30));
        var layout = new TextLayout(text, new Typeface(LinuxFonts.Resolve("Lato")), size, Brushes.White,
            TextAlignment.Center, TextWrapping.Wrap, maxWidth: area.Width * 0.9, lineHeight: size * 1.4);
        layout.Draw(ctx, new Point(area.Width * 0.05, Math.Max(0, (area.Height - layout.Height) / 2)));
    }

    private static IBrush Background(DisplaySettings s, Rect area)
    {
        if (!s.GradientEnabled) return Solid(s.BackgroundColor, Colors.Black);
        var stops = new GradientStops
        {
            new GradientStop(Parse(s.GradientColor1, Colors.Black), 0),
            new GradientStop(Parse(s.GradientColor2, Colors.Black), 1),
        };
        if (s.GradientType == "radial") return new RadialGradientBrush { GradientStops = stops };
        double rad = s.GradientAngle * Math.PI / 180.0;
        return new LinearGradientBrush
        {
            GradientStops = stops,
            StartPoint = new RelativePoint(0.5 - Math.Cos(rad) / 2, 0.5 - Math.Sin(rad) / 2, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0.5 + Math.Cos(rad) / 2, 0.5 + Math.Sin(rad) / 2, RelativeUnit.Relative),
        };
    }

    private static Color Parse(string hex, Color fallback) => Color.TryParse(hex, out var c) ? c : fallback;
    private static IBrush Solid(string hex, Color fallback) => new SolidColorBrush(Parse(hex, fallback));

    /// <summary>fill = UniformToFill (tło), inaczej Uniform (slajd-obrazek). Brak/zepsuty plik = nic nie rysuj (zostaje kolor) + wpis w logu.</summary>
    private void DrawImage(DrawingContext ctx, Rect area, string? storedPath, double opacity, bool fill)
    {
        if (string.IsNullOrEmpty(storedPath)) return;
        var bmp = Load(ImageStorage.Resolve(storedPath));
        if (bmp == null || bmp.Size.Width <= 0 || bmp.Size.Height <= 0) return;
        double sx = area.Width / bmp.Size.Width, sy = area.Height / bmp.Size.Height;
        double k = fill ? Math.Max(sx, sy) : Math.Min(sx, sy);
        var dest = new Size(bmp.Size.Width * k, bmp.Size.Height * k);
        using var _ = ctx.PushOpacity(Math.Clamp(opacity, 0, 1));
        ctx.DrawImage(bmp, new Rect(bmp.Size), new Rect((area.Width - dest.Width) / 2, (area.Height - dest.Height) / 2, dest.Width, dest.Height));
    }

    /// <summary>Podglądy są małe: pełne zdjęcie w każdym z nich zajęłoby pamięć minipc.</summary>
    private static Bitmap Small(Bitmap full)
    {
        double k = 960.0 / Math.Max(full.PixelSize.Width, full.PixelSize.Height);
        if (k >= 1) return full;
        using (full)
            return full.CreateScaledBitmap(new PixelSize(Math.Max(1, (int)(full.PixelSize.Width * k)), Math.Max(1, (int)(full.PixelSize.Height * k))));
    }

    private Bitmap? Load(string path)
    {
        if (_bitmaps.TryGetValue(path, out var cached)) return cached;
        if (_bitmaps.Count >= 6) { foreach (var b in _bitmaps.Values) b?.Dispose(); _bitmaps.Clear(); }
        Bitmap? bmp = null;
        try
        {
            if (File.Exists(path)) bmp = _sample == null ? new Bitmap(path) : Small(new Bitmap(path));
            else AppLog.Write("Linux", $"Brak pliku obrazka: {path}");
        }
        catch (Exception ex) { AppLog.Write("Linux", $"Nie da się wczytać obrazka {path}: {ex.Message}"); }
        _bitmaps[path] = bmp;
        return bmp;
    }
}
