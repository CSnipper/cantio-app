using Avalonia.Controls;
using Cantio.Services;

namespace Cantio.Linux;

internal sealed partial class AboutTab : UserControl
{
    public AboutTab()
    {
        InitializeComponent();
        VersionText.Text = $"Wersja {PilotStatus.AppVersion()}";
        LogPath.Text = AppLog.LogDirectory;
        Qr.Source = QrImage.Create("https://cantio.app");
    }
}
