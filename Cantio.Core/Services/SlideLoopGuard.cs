namespace Cantio.Services;

/// <summary>
/// Stan pętli slajdów dla okna operatora na Linuksie (odpowiednik <c>IsLooping</c> + <c>_loopAdvancing</c> z <c>DisplayViewModel</c>).
/// Pętla staje przy KAŻDYM zdarzeniu sesji spoza kroku timera (także z Pilota); okno woła <see cref="Stop"/> jawnie tam,
/// gdzie akcja operatora nie wywołuje zdarzenia (no-op ◀ ▶ na skraju, klik bieżącej pozycji, otwarcie nakładki).
/// Tylko z wątku UI (sesja jest jednowątkowa); krok idzie przez <see cref="ProjectionSession.GoToSlide"/>, które wysyła zdarzenia synchronicznie.
/// </summary>
public sealed class SlideLoopGuard : IDisposable
{
    private readonly ProjectionSession _s;
    private bool _stepping;

    public SlideLoopGuard(ProjectionSession session)
    {
        _s = session;
        _s.SlideStateChanged += OnSessionEvent;
        _s.SetlistStateChanged += OnSessionEvent;
        _s.ProjectionChanged += OnSessionEvent;
    }

    public bool IsRunning { get; private set; }

    /// <summary>Pętla staje (z kroku timera, z okna albo ze zdarzenia sesji); okno zatrzymuje wtedy swój timer.</summary>
    public event Action? Stopped;

    /// <summary>Start tylko, gdy jest co przewijać (min. 2 slajdy, nie psalm, ekran niewygaszony). false = bez zmian.</summary>
    public bool TryStart()
    {
        if (IsRunning) return true;
        if (!SlideLoop.CanStart(_s.IsPsalm, _s.Slides.Count, _s.ScreenBlanked)) return false;
        IsRunning = true;
        return true;
    }

    /// <summary>Jeden krok timera: następny slajd z zawinięciem; brak slajdów = stop.</summary>
    public void Step()
    {
        if (!IsRunning) return;
        int next = SlideLoop.NextIndex(_s.CurrentSlideIndex, _s.Slides.Count);
        if (next < 0) { Stop(); return; }
        _stepping = true;
        try { _s.GoToSlide(next); }
        finally { _stepping = false; }
    }

    /// <summary>Bezpieczne do wielokrotnego wywołania.</summary>
    public void Stop()
    {
        if (!IsRunning) return;
        IsRunning = false;
        Stopped?.Invoke();
    }

    private void OnSessionEvent()
    {
        if (!_stepping) Stop();
    }

    public void Dispose()
    {
        _s.SlideStateChanged -= OnSessionEvent;
        _s.SetlistStateChanged -= OnSessionEvent;
        _s.ProjectionChanged -= OnSessionEvent;
    }
}
