using System.Net.WebSockets;

namespace Cantio.Services;

/// <summary>
/// Obsługa sterowania z Pilota bez WPF: komendy next/prev/blank/goto/goto_song idą do
/// <see cref="IPilotSession"/>, a zmiany stanu sesji są rozgłaszane jako `slide` i `setlist`.
/// Gospodarz sam wywołuje <see cref="SendStateToAsync"/> ze swojego handlera `ClientConnected`,
/// żeby kolejność komunikatów po połączeniu (kategorie → slide → setlist → ...) została jego.
/// </summary>
public sealed class PilotSessionController
{
    private readonly RemoteControlServer _server;
    private readonly IPilotSession _session;

    public PilotSessionController(RemoteControlServer server, IPilotSession session, Action<Action> invokeOnUi)
    {
        _server = server;
        _session = session;

        server.NextRequested  += (_, _) => invokeOnUi(session.NextSlide);
        server.PrevRequested  += (_, _) => invokeOnUi(session.PrevSlide);
        server.BlankRequested += (_, _) => invokeOnUi(session.ToggleBlank);
        server.GotoRequested += idx =>
            invokeOnUi(() =>
            {
                if (idx >= 0 && idx < session.Slides.Count)
                    session.GoToSlide(idx);
            });
        server.GotoSongRequested += idx =>
            invokeOnUi(() =>
            {
                if (idx >= 0 && idx < session.SetlistItems.Count)
                    session.ShowSetlistItem(idx);
            });

        // Bez scalania i deduplikacji: przy wczytaniu zestawu lecą dwa broadcasty `setlist`
        // (tożsamość + kolekcja) — ten sam komunikat, idempotentny po stronie telefonu,
        // i nie tworzy pętli (broadcast nie rusza sesji).
        session.SlideStateChanged   += async () => await BroadcastSlideStateAsync();
        session.SetlistStateChanged += async () => await BroadcastSetlistStateAsync();
    }

    private string BuildSlideJson()
    {
        var s       = _session;
        var text    = SlideText.StripBlankMarks(SlideText.StripFormatTags(s.CurrentSlideText));
        var index   = s.CurrentSlideIndex;
        var total   = s.Slides.Count;
        var slides  = s.Slides.Select(x => SlideText.StripBlankMarks(SlideText.StripFormatTags(x.Text)).Trim()).ToList();
        var kinds   = s.Slides.Select(SlideKind.FromSlide).ToList();
        var kind    = index >= 0 && index < s.Slides.Count
            ? SlideKind.FromSlide(s.Slides[index]) : SlideKind.Verse;
        // Pole imageRef leci TYLKO gdy bieżący slajd jest obrazkiem — inaczej Pilot pokazuje tekst jak dotąd.
        return RemoteControlServer.BuildSlideJson(
            text, s.Title, index, total, s.ScreenBlanked, slides, kinds, kind, s.CurrentImageRef);
    }

    // Pozycje zestawu składa WYŁĄCZNIE PilotSetlistItems — obie ścieżki (broadcast i wysyłka
    // do świeżego klienta) biorą tę samą listę pól. Do v1.67 były to dwa niezależne obiekty
    // anonimowe i tekst jednorazowy leciał na łącze jako {id:0,title:""}.
    //
    // Snapshot niesie też TOŻSAMOŚĆ bieżącej listy (`LoadedSetlistId/Name`) — telefon musi
    // wiedzieć, który rekord bazy ma zaproponować do nadpisania przy „Zapisz". Gdy lista nie
    // pochodzi z zapisanego zestawu, id jest 0 i builder wysyła `setlistId: 0` (jawne odpięcie), a `name` pomija.
    private (List<PilotSetlistItems.Entry> Items, int ActiveIndex, int SetlistId, string Name) SetlistSnapshot()
        => (PilotSetlistItems.From(_session.SetlistItems),
            _session.ActiveSetlistIndex,
            _session.LoadedSetlistId,
            _session.LoadedSetlistName);

    // Nie połyka wyjątków — łapie je handler `ClientConnected` gospodarza.
    public async Task SendStateToAsync(WebSocket ws)
    {
        await _server.SendToClientAsync(ws, BuildSlideJson());
        var (items, activeIndex, setlistId, name) = SetlistSnapshot();
        await _server.SendToClientAsync(ws,
            PilotSetlistItems.BuildSetlistJson(items, activeIndex, setlistId, name));
    }

    public async Task BroadcastSlideStateAsync()
    {
        // Stan czytany poza try: połykamy tylko błędy wysyłki, nie błędy odczytu sesji.
        var json = BuildSlideJson();
        if (!_server.IsRunning) return;
        try { await _server.BroadcastJsonAsync(json); }
        catch { }
    }

    public async Task BroadcastSetlistStateAsync()
    {
        var (items, activeIndex, setlistId, name) = SetlistSnapshot();
        if (!_server.IsRunning) return;
        try { await _server.BroadcastSetlistAsync(items, activeIndex, setlistId, name); }
        catch { }
    }
}
