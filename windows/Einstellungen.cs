using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace Wolkenwerk;

/// <summary>Einstellungen in %APPDATA%\Wolkenwerk. Das Passwort wird mit Windows (DPAPI) verschlüsselt.</summary>
internal sealed class Einstellungen
{
    public static readonly string Ordner = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Wolkenwerk");
    static readonly string Datei = Path.Combine(Ordner, "einstellungen.json");

    public string Server { get; set; } = "http://192.168.1.30:8070";
    public string Sync { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Wolkenwerk");
    public string PasswortVerschluesselt { get; set; } = "";
    public bool Eingerichtet { get; set; }

    public string Passwort
    {
        get
        {
            if (string.IsNullOrEmpty(PasswortVerschluesselt)) return "";
            try
            {
                return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(PasswortVerschluesselt), null, DataProtectionScope.CurrentUser));
            }
            catch { return ""; }
        }
        set => PasswortVerschluesselt = string.IsNullOrEmpty(value) ? "" :
            Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(value), null, DataProtectionScope.CurrentUser));
    }

    public static Einstellungen Laden()
    {
        Directory.CreateDirectory(Ordner);
        try { return JsonSerializer.Deserialize<Einstellungen>(File.ReadAllText(Datei)) ?? new Einstellungen(); }
        catch { return new Einstellungen(); }
    }

    public void Speichern()
    {
        Directory.CreateDirectory(Ordner);
        File.WriteAllText(Datei, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
    }

    const string RunSchluessel = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public static bool Autostart
    {
        get
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunSchluessel);
            return k?.GetValue("Wolkenwerk") != null;
        }
        set
        {
            using var k = Registry.CurrentUser.CreateSubKey(RunSchluessel);
            if (value) k.SetValue("Wolkenwerk", $"\"{Environment.ProcessPath}\"");
            else k.DeleteValue("Wolkenwerk", false);
        }
    }
}

internal static class Log
{
    static readonly object sperre = new();
    static readonly string Datei = Path.Combine(Einstellungen.Ordner, "log.txt");

    public static void Text(string t)
    {
        lock (sperre)
        {
            try
            {
                if (File.Exists(Datei) && new FileInfo(Datei).Length > 2_000_000) File.Delete(Datei);
                File.AppendAllText(Datei, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {t}{Environment.NewLine}", new System.Text.UTF8Encoding(true));
            }
            catch { }
        }
    }

    public static void Fehler(Exception e) => Text("FEHLER " + e);
}
