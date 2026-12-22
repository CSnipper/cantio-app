using Cantio.Helpers;
using Cantio.Services;

namespace Cantio.Linux;

/// <summary>
/// Okablowanie Pilota Linuxa (sesja + komendy zestawów/śpiewnika + komendy administracyjne) bez zależności od Avalonii:
/// wołane ze Startup.StartServerAsync, a harness testowy kompiluje ten sam plik (LinuxCoverageTests). Zależne od UI
/// są tylko przekazane delegaty (<paramref name="marshal"/>, <paramref name="invokeOnUi"/>) i wywołania zwrotne.
/// </summary>
internal static class PilotWiring
{
    public static (PilotSessionController Pilot, PilotAdminCommands Admin) Wire(RemoteControlServer server, DatabaseService db,
        ProjectionSession session, Func<Func<Task>, Task> marshal, Action<Action> invokeOnUi, DevicesHost devices,
        PilotHostCallbacks hostCallbacks, PilotAdminCallbacks adminCallbacks, Task<IPilotUpdateHost?>? updateHost = null)
    {
        if (updateHost != null)   // aktualizacja z Pilota (6b); Windows jej nie podpina
        {
            var updates = new PilotUpdate.UploadStore(new UpdateMarkers(AppPaths.Root));
            server.ClientDisconnected += updates.DropOwner;
            server.UpdateCommandRequested += async (ws, raw) =>
            {
                if (await updateHost is not { } host) return;   // nie ma gospodarza: cisza jak na Windows
                await PilotUpdate.HandleAsync(raw, ws, updates, host, json => server.SendToClientAsync(ws, json), server.BroadcastJsonAsync);
            };
        }
        var pilot = new PilotSessionController(server, session, invokeOnUi);
        _ = new PilotHostCommands(server, db, session, marshal, invokeOnUi, pilot,
            new PilotImages.UploadStore(), PilotImageScaler.Scale, hostCallbacks);
        var admin = new PilotAdminCommands(server, db, marshal, devices, adminCallbacks);
        return (pilot, admin);
    }
}
