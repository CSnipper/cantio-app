using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Cantio.Services;

public sealed record BaseInfo(string BaseId, string LibraryId, string ParishName);

/// <summary>
/// Tożsamość bazy w tabeli <c>Settings</c> (bez migracji): <c>base_id</c> = która parafia,
/// <c>library_id</c> = „te numery pieśni”, <c>parish_name</c> = nazwa dla człowieka.
/// </summary>
public static class BaseIdentity
{
    public const string KeyBaseId     = "base_id";
    public const string KeyLibraryId  = "library_id";
    public const string KeyParishName = "parish_name";
    public const int MaxParishNameLength = 60;

    public static string NewId() => Guid.NewGuid().ToString();

    /// <summary>Przy każdym starcie: brakujące identyfikatory dopisywane raz.</summary>
    public static async Task EnsureAsync(DatabaseService db)
    {
        foreach (var key in new[] { KeyBaseId, KeyLibraryId })
            if (string.IsNullOrEmpty(await db.GetSettingAsync(key)))
                await db.SaveSettingAsync(key, NewId());
    }

    public static BaseInfo Read(DatabaseService db) => new(
        db.GetSettingSync(KeyBaseId) ?? "",
        db.GetSettingSync(KeyLibraryId) ?? "",
        db.GetSettingSync(KeyParishName) ?? "");

    /// <summary>Komunikat <c>base_info</c>. Przed uwierzytelnieniem wychodzi WYŁĄCZNIE <c>baseId</c>.</summary>
    public static string BuildJson(BaseInfo info, bool authed) => authed
        ? JsonSerializer.Serialize(new
        {
            type       = "base_info",
            baseId     = info.BaseId,
            libraryId  = info.LibraryId,
            parishName = info.ParishName,
            features   = Array.Empty<string>()
        })
        : JsonSerializer.Serialize(new { type = "base_info", baseId = info.BaseId });

    /// <summary>
    /// Ustala tożsamość bazy, która zaraz zastąpi bieżącą. <paramref name="incomingPath"/> to nasza
    /// kopia robocza, nigdy plik użytkownika.
    /// </summary>
    public static void Adopt(string incomingPath, string currentPath)
    {
        var current = new Dictionary<string, string>();
        // Uszkodzona bieżąca baza nie może blokować przywrócenia dobrej kopii. Inny błąd (blokada, dysk) przerywa:
        // bez znanej tożsamości komputer przejąłby cudzą.
        if (File.Exists(currentPath))
        {
            try
            {
                current = ReadCurrent(currentPath, incomingPath + ".cur") ?? current;
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode is 11 or 26) { AppLog.Write("BaseIdentity", $"Bieżąca baza nieczytelna: {ex.Message}"); }
        }

        using var con = Open(incomingPath);
        var incoming = ReadIdentity(con);
        if (incoming is null) return;   // bez tabeli Settings: nie ma gdzie pisać

        var curId   = current.GetValueOrDefault(KeyBaseId, "");
        var curName = current.GetValueOrDefault(KeyParishName, "");
        var inId    = incoming.GetValueOrDefault(KeyBaseId, "");
        var inName  = incoming.GetValueOrDefault(KeyParishName, "");

        if (inId.Length == 0)
        {
            // Kopia sprzed tożsamości: ta sama parafia, ale numery pieśni mogą być inne.
            Set(con, KeyLibraryId, NewId());
        }
        else if (inId == curId || inName.Trim().Length == 0 || curName.Trim().Length == 0 ||
                 DatabaseService.NameEquals(inName, curName))
            return;

        if (curId.Length > 0)
        {
            Set(con, KeyBaseId, curId);
            Set(con, KeyParishName, curName);
        }
        Execute(con, "PRAGMA wal_checkpoint(TRUNCATE)");
    }

    /// <summary>Tylko odczyt: żywa baza i jej dzienniki zostają nietknięte aż do podmiany.</summary>
    private static Dictionary<string, string>? ReadCurrent(string path, string scratch)
    {
        try
        {
            using var con = Open(path, SqliteOpenMode.ReadOnly);
            return ReadIdentity(con);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 8)   // READONLY: dziennik przerwanej transakcji wymaga wycofania
        {
            string[] suffixes = ["", "-wal", "-journal"];
            try
            {
                foreach (var s in suffixes)
                    if (File.Exists(path + s)) File.Copy(path + s, scratch + s, overwrite: true);
                using var con = Open(scratch);
                return ReadIdentity(con);
            }
            finally { foreach (var s in suffixes.Append("-shm")) File.Delete(scratch + s); }
        }
    }

    private static SqliteConnection Open(string path, SqliteOpenMode mode = SqliteOpenMode.ReadWrite)
    {
        var con = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = path, Mode = mode, Pooling = false }.ToString());
        con.Open();
        return con;
    }

    private static Dictionary<string, string>? ReadIdentity(SqliteConnection con)
    {
        using var cmd = con.CreateCommand();
        cmd.CommandText = "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='Settings'";
        if (Convert.ToInt32(cmd.ExecuteScalar()) == 0) return null;

        cmd.CommandText = "SELECT Key, Value FROM Settings WHERE Key IN ('base_id','library_id','parish_name')";
        var result = new Dictionary<string, string>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) result[r.GetString(0)] = r.IsDBNull(1) ? "" : r.GetString(1);
        return result;
    }

    private static void Set(SqliteConnection con, string key, string value)
    {
        if (Execute(con, "UPDATE Settings SET Value=$v WHERE Key=$k", key, value) == 0)
            Execute(con, "INSERT INTO Settings (Key, Value) VALUES ($k, $v)", key, value);
    }

    private static int Execute(SqliteConnection con, string sql, string? key = null, string? value = null)
    {
        using var cmd = con.CreateCommand();
        cmd.CommandText = sql;
        if (key != null) cmd.Parameters.AddWithValue("$k", key);
        if (value != null) cmd.Parameters.AddWithValue("$v", value);
        return cmd.ExecuteNonQuery();
    }
}
