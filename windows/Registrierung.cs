using System.Security.Principal;
using Windows.Security.Cryptography;
using Windows.Storage;
using Windows.Storage.Provider;

namespace Wolkenwerk;

/// <summary>Meldet den Wolkenwerk-Ordner bei Windows als Cloud-Ordner an (Eintrag links im Explorer).</summary>
internal static class Registrierung
{
    static string Id => $"Wolkenwerk!{WindowsIdentity.GetCurrent().User!.Value}!Standard";

    public static async Task AnmeldenAsync(string ordner)
    {
        Directory.CreateDirectory(ordner);
        try
        {
            var vorhanden = StorageProviderSyncRootManager.GetSyncRootInformationForId(Id);
            if (vorhanden != null && string.Equals(vorhanden.Path?.Path?.TrimEnd('\\'), ordner.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                return;
            StorageProviderSyncRootManager.Unregister(Id);
        }
        catch { /* noch nicht angemeldet */ }

        string symbol = Path.Combine(AppContext.BaseDirectory, "wolkenwerk.ico");
        var info = new StorageProviderSyncRootInfo
        {
            Id = Id,
            Path = await StorageFolder.GetFolderFromPathAsync(ordner),
            DisplayNameResource = "Wolkenwerk",
            IconResource = File.Exists(symbol) ? symbol : Environment.ProcessPath + ",0",
            HydrationPolicy = StorageProviderHydrationPolicy.Full,
            HydrationPolicyModifier = StorageProviderHydrationPolicyModifier.None,
            PopulationPolicy = StorageProviderPopulationPolicy.Full,
            InSyncPolicy = StorageProviderInSyncPolicy.Default,
            HardlinkPolicy = StorageProviderHardlinkPolicy.None,
            ShowSiblingsAsGroup = false,
            Version = "0.1.0",
            Context = CryptographicBuffer.ConvertStringToBinary(Id, BinaryStringEncoding.Utf8),
        };
        StorageProviderSyncRootManager.Register(info);
        Log.Text($"Cloud-Ordner angemeldet: {ordner}");
    }

    public static void Abmelden(string ordner)
    {
        try { StorageProviderSyncRootManager.Unregister(Id); }
        catch (Exception e) { Log.Fehler(e); }
        try { Cf.CfUnregisterSyncRoot(ordner); } catch { }
    }
}
