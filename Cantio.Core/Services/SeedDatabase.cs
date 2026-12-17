namespace Cantio.Services;

public enum SeedResult
{
    /// <summary>Baza (albo jej plik -wal) już jest — nietknięta.</summary>
    Existing,
    /// <summary>Brakowało bazy; skopiowano startową z paczki.</summary>
    Copied,
    /// <summary>Brak bazy i brak kopii startowej — wołający pokazuje „Brak bazy danych".</summary>
    NoSeed
}

/// <summary>Baza startowa z paczki programu (jak <c>App.xaml.cs</c> na Windows): kopiowana tylko, gdy bazy nie ma.</summary>
public static class SeedDatabase
{
    public static SeedResult EnsureCopied(string dataDbPath, string seedDbPath)
    {
        // -wal bez bazy to ślad po bazie z nieskończonym zapisem — nie zakładamy na niego nowej
        if (File.Exists(dataDbPath) || File.Exists(dataDbPath + "-wal")) return SeedResult.Existing;
        if (!File.Exists(seedDbPath)) return SeedResult.NoSeed;

        var dir = Path.GetDirectoryName(Path.GetFullPath(dataDbPath))!;
        bool dirExisted = Directory.Exists(dir);
        Directory.CreateDirectory(dir);
        if (!dirExisted && OperatingSystem.IsLinux()) File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        // kopia obok i przeniesienie: przerwany start nie zostawia połówki bazy pod docelową nazwą
        var tmp = dataDbPath + ".seed";
        File.Copy(seedDbPath, tmp, overwrite: true);
        if (OperatingSystem.IsLinux()) File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.Move(tmp, dataDbPath);
        return SeedResult.Copied;
    }
}
