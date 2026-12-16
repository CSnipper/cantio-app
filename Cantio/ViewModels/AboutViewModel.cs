using Cantio.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;

namespace Cantio.ViewModels;

public partial class AboutViewModel : ObservableObject
{
    private static readonly HttpClient _http = new();

    /// <summary>Tylko https i host GitHuba (github.com, *.githubusercontent.com — tam kończą przekierowania assetów).</summary>
    public static bool IsAllowedDownloadUri(Uri? uri)
        => uri is { IsAbsoluteUri: true } && uri.Scheme == Uri.UriSchemeHttps
           && (uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
               || uri.Host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase));

    /// <summary>Tag trafia do nazwy pliku w Temp: po zdjęciu wiodącego „v" tylko cyfry i kropki, parsowalne jako Version.</summary>
    public static bool IsValidVersionTag(string? tag)
    {
        var v = tag?.StartsWith('v') == true ? tag[1..] : tag;
        return !string.IsNullOrEmpty(v) && v.All(c => char.IsAsciiDigit(c) || c == '.') && Version.TryParse(v, out _);
    }

    public string AppVersion
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version;
            return v != null ? $"{v.Major}.{v.Minor}" : "?";
        }
    }

    [ObservableProperty] private bool _isCheckingUpdate = false;
    [ObservableProperty] private bool _isUpdateAvailable = false;
    [ObservableProperty] private string _latestVersion = string.Empty;
    [ObservableProperty] private string _releaseNotes = string.Empty;
    [ObservableProperty] private string _downloadUrl = string.Empty;
    [ObservableProperty] private bool _isDownloading = false;
    [ObservableProperty] private int _downloadProgress = 0;

    [RelayCommand]
    private async Task CheckForUpdateAsync()
    {
        IsCheckingUpdate = true;
        IsUpdateAvailable = false;
        ReleaseNotes = string.Empty;
        DownloadUrl = string.Empty;
        try
        {
            var result = await FetchLatestReleaseAsync();
            if (result is not null)
            {
                LatestVersion  = result.Value.Version;
                DownloadUrl    = result.Value.DownloadUrl;
                ReleaseNotes   = result.Value.ReleaseNotes;
                IsUpdateAvailable = true;
            }
        }
        finally { IsCheckingUpdate = false; }
    }

    private bool _isPromptActive;

    // prompt=false (cogodzinne sprawdzenie): tylko odświeża stan w „O programie", bez okna przerywającego mszę
    public async Task CheckAndPromptAsync(bool prompt)
    {
        if (_isPromptActive) return;
        _isPromptActive = true;
        try
        {
            var result = await FetchLatestReleaseAsync();
            if (result is null) return;

            LatestVersion     = result.Value.Version;
            DownloadUrl       = result.Value.DownloadUrl;
            ReleaseNotes      = result.Value.ReleaseNotes;
            IsUpdateAvailable = true;

            if (!prompt) return;

            // Tryb serwerowy: brak operatora, więc pytanie „zainstalować?" zawiesiłoby aplikację
            // na zawsze. Aktualizacji tu NIE automatyzujemy — zostaje ślad w logu.
            if (!AppModeRules.CanShowBlockingDialog(AppMode.Current))
            {
                AppLog.Write("Update", $"Dostępna nowa wersja {LatestVersion} — pominięto pytanie (tryb serwerowy).");
                return;
            }

            var choice = MessageBox.Show(
                $"Dostępna jest nowa wersja Cantio {LatestVersion}.\n\nCzy chcesz ją teraz zainstalować?",
                "Aktualizacja", MessageBoxButton.YesNo, MessageBoxImage.Information, MessageBoxResult.No);

            if (choice == MessageBoxResult.Yes)
            {
                // Okno „O programie" może być zamknięte — pokaż postęp w małym oknie na czas pobierania
                var bar = new System.Windows.Controls.ProgressBar { Minimum = 0, Maximum = 100, Height = 12, Margin = new Thickness(0, 10, 0, 0) };
                bar.SetBinding(System.Windows.Controls.Primitives.RangeBase.ValueProperty, new System.Windows.Data.Binding(nameof(DownloadProgress)) { Source = this });
                var label = new System.Windows.Controls.TextBlock { Text = Application.Current.TryFindResource("About.Downloading") as string ?? "Downloading..." };
                var panel = new System.Windows.Controls.StackPanel { Margin = new Thickness(20) };
                panel.Children.Add(label); panel.Children.Add(bar);
                var win = new Window
                {
                    Title = "Cantio", Content = panel, Width = 320, SizeToContent = SizeToContent.Height,
                    WindowStartupLocation = WindowStartupLocation.CenterScreen, ResizeMode = ResizeMode.NoResize, Topmost = true
                };
                win.Show();
                try { await DownloadAndInstallAsync(); }
                finally { win.Close(); }
            }
        }
        finally { _isPromptActive = false; }
    }

    private async Task<(string Version, string DownloadUrl, string ReleaseNotes)?> FetchLatestReleaseAsync()
    {
        try
        {
            _http.DefaultRequestHeaders.UserAgent.Clear();
            _http.DefaultRequestHeaders.UserAgent.ParseAdd("Cantio/" + AppVersion);
            var json = await _http.GetFromJsonAsync<JsonElement>(
                "https://api.github.com/repos/CSnipper/cantio-app/releases/latest");

            var latest = json.GetProperty("tag_name").GetString()?.TrimStart('v') ?? string.Empty;
            if (string.IsNullOrEmpty(latest)) return null;
            if (!IsValidVersionTag(latest)) { AppLog.Write("Update", $"Pominięto tag o niepoprawnym formacie: '{latest}'"); return null; }
            // Wersja zainstalowana nowsza niż opublikowana nie jest aktualizacją; przy błędzie parsowania porównanie napisów
            bool upToDate;
            if (Version.TryParse(latest, out var lv) && Version.TryParse(AppVersion, out var cv))
                upToDate = lv <= cv;
            else
                upToDate = latest == AppVersion;
            if (upToDate) return null;

            var notes = json.TryGetProperty("body", out var body)
                ? body.GetString() ?? string.Empty : string.Empty;

            string downloadUrl = string.Empty;
            if (json.TryGetProperty("assets", out var assets))
            {
                bool isX86 = RuntimeInformation.ProcessArchitecture == Architecture.X86;
                string archSuffix = isX86 ? "-x86.exe" : ".exe";

                foreach (var asset in assets.EnumerateArray())
                {
                    var name = asset.GetProperty("name").GetString() ?? "";
                    if (name.EndsWith(archSuffix, StringComparison.OrdinalIgnoreCase)
                        && (isX86 || !name.EndsWith("-x86.exe", StringComparison.OrdinalIgnoreCase)))
                    {
                        downloadUrl = asset.GetProperty("browser_download_url").GetString() ?? "";
                        break;
                    }
                }
                if (string.IsNullOrEmpty(downloadUrl))
                    foreach (var asset in assets.EnumerateArray())
                    {
                        var name = asset.GetProperty("name").GetString() ?? "";
                        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                        {
                            downloadUrl = asset.GetProperty("browser_download_url").GetString() ?? "";
                            break;
                        }
                    }
            }

            return (latest, downloadUrl, notes);
        }
        catch { return null; }
    }

    [RelayCommand(CanExecute = nameof(CanDownload))]
    private async Task DownloadAndInstallAsync()
    {
        IsDownloading = true;
        DownloadProgress = 0;
        try
        {
            var badMsg = Application.Current.TryFindResource("About.BadDownloadUrl") as string ?? "Invalid download address.";
            if (!Uri.TryCreate(DownloadUrl, UriKind.Absolute, out var uri) || !IsAllowedDownloadUri(uri) || !IsValidVersionTag(LatestVersion))
            {
                AppLog.Write("Update", $"Niepoprawny adres pobierania '{DownloadUrl}' lub wersja '{LatestVersion}'");
                throw new InvalidOperationException(badMsg);
            }
            var tempFile = Path.Combine(Path.GetTempPath(), $"CantioSetup-{LatestVersion}.exe");
            using var response = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead);
            response.EnsureSuccessStatusCode();
            // Host po przekierowaniach tym samym warunkiem — inaczej obcy serwer podłożyłby instalator
            if (!IsAllowedDownloadUri(response.RequestMessage?.RequestUri))
            {
                AppLog.Write("Update", $"Przekierowanie na niedozwolony adres: '{response.RequestMessage?.RequestUri}'");
                throw new InvalidOperationException(badMsg);
            }
            var total = response.Content.Headers.ContentLength ?? -1L;
            await using (var fs = File.Create(tempFile))
            await using (var stream = await response.Content.ReadAsStreamAsync())
            {
                var buf = new byte[65536]; long downloaded = 0; int read;
                while ((read = await stream.ReadAsync(buf)) > 0)
                {
                    await fs.WriteAsync(buf.AsMemory(0, read));
                    downloaded += read;
                    if (total > 0) DownloadProgress = (int)(downloaded * 100 / total);
                }
            }
            Process.Start(new ProcessStartInfo(tempFile) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            IsDownloading = false;
            AppLog.Write("Update", $"Aktualizacja do {LatestVersion} nie powiodła się: {ex}");
            if (AppModeRules.CanShowBlockingDialog(AppMode.Current))
                MessageBox.Show(string.Format(Application.Current.TryFindResource("About.UpdateFailed") as string ?? "{0}", ex.Message),
                    "Cantio", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        App.IsShuttingDown = true;
        Application.Current.Shutdown();
    }

    private bool CanDownload() => !IsDownloading && !string.IsNullOrEmpty(DownloadUrl);

    partial void OnIsDownloadingChanged(bool value) => DownloadAndInstallCommand.NotifyCanExecuteChanged();
    partial void OnDownloadUrlChanged(string value) => DownloadAndInstallCommand.NotifyCanExecuteChanged();

    [RelayCommand]
    private static void OpenWebsite() =>
        Process.Start(new ProcessStartInfo("https://cantio.app") { UseShellExecute = true });

    [RelayCommand]
    private static void OpenGitHub() =>
        Process.Start(new ProcessStartInfo("https://github.com/CSnipper/cantio-app/") { UseShellExecute = true });
}
