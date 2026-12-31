using Avalonia.Controls;

namespace Cantio.Linux;

internal sealed partial class SupportTab : UserControl
{
    private const string Url = "https://buycoffee.to/marekwojtaszek";   // jak przycisk WESPRZYJ na Windows

    public SupportTab()
    {
        InitializeComponent();
        Address.Text = Url;
        Qr.Source = QrImage.Create(Url);
    }
}
