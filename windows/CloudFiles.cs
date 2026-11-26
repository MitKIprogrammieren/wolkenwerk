using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Wolkenwerk;

/// <summary>
/// Schnittstelle zur Windows-Cloud-Dateien-API (cldapi.dll) – dieselbe Technik wie OneDrive
/// für „Dateien auf Abruf“. Die Strukturen werden byteweise geschrieben, damit die Abstände
/// exakt den C-Strukturen aus cfapi.h (64 Bit) entsprechen.
/// </summary>
internal static class Cf
{
    // Rückruf-Arten (CF_CALLBACK_TYPE)
    public const int FETCH_DATA = 0;
    public const int CANCEL_FETCH_DATA = 2;
    public const int FETCH_PLACEHOLDERS = 3;
    public const int NOTIFY_DELETE = 9;
    public const int NOTIFY_RENAME = 11;
    public const uint NONE = 0xffffffff;

    // Operationen (CF_OPERATION_TYPE)
    public const int OP_TRANSFER_DATA = 0;
    public const int OP_TRANSFER_PLACEHOLDERS = 4;
    public const int OP_ACK_DELETE = 6;
    public const int OP_ACK_RENAME = 7;

    public const int STATUS_SUCCESS = 0;
    public const int STATUS_UNSUCCESSFUL = unchecked((int)0xC0000001);
    public const int STATUS_CLOUD_FILE_UNSUCCESSFUL = unchecked((int)0xC000CF14);
    public const int STATUS_CLOUD_FILE_ACCESS_DENIED = unchecked((int)0xC000CF18);

    public const int PLACEHOLDER_FLAG_DISABLE_ON_DEMAND_POPULATION = 1;
    public const int PLACEHOLDER_FLAG_MARK_IN_SYNC = 2;
    public const int TRANSFER_PLACEHOLDERS_FLAG_DISABLE_ON_DEMAND_POPULATION = 1;

    public const int CONNECT_FLAG_REQUIRE_PROCESS_INFO = 2;
    public const int CONNECT_FLAG_REQUIRE_FULL_FILE_PATH = 4;

    public const int CONVERT_FLAG_MARK_IN_SYNC = 1;
    public const int IN_SYNC_STATE_IN_SYNC = 1;

    public const int FILE_ATTRIBUTE_DIRECTORY = 0x10;
    public const int FILE_ATTRIBUTE_NORMAL = 0x80;
    public const int FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS = 0x400000;
    public const int FILE_ATTRIBUTE_PINNED = 0x80000;
    public const int FILE_ATTRIBUTE_UNPINNED = 0x100000;

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate void Rueckruf(IntPtr info, IntPtr parameter);

    [DllImport("cldapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    public static extern int CfConnectSyncRoot(string syncRootPath, IntPtr callbackTable, IntPtr callbackContext, int connectFlags, out long connectionKey);

    [DllImport("cldapi.dll", ExactSpelling = true)]
    public static extern int CfDisconnectSyncRoot(long connectionKey);

    [DllImport("cldapi.dll", ExactSpelling = true)]
    public static extern int CfExecute(IntPtr opInfo, IntPtr opParams);

    [DllImport("cldapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    public static extern int CfCreatePlaceholders(string baseDirectoryPath, IntPtr placeholderArray, uint placeholderCount, int createFlags, out uint entriesProcessed);

    [DllImport("cldapi.dll", ExactSpelling = true)]
    public static extern int CfConvertToPlaceholder(SafeFileHandle fileHandle, IntPtr fileIdentity, uint fileIdentityLength, int convertFlags, out long convertUsn, IntPtr overlapped);

    [DllImport("cldapi.dll", ExactSpelling = true)]
    public static extern int CfSetInSyncState(SafeFileHandle fileHandle, int inSyncState, int inSyncFlags, IntPtr inSyncUsn);

    [DllImport("cldapi.dll", ExactSpelling = true)]
    public static extern int CfGetPlaceholderInfo(SafeFileHandle fileHandle, int infoClass, IntPtr infoBuffer, uint infoBufferLength, out uint returnedLength);

    [DllImport("cldapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    public static extern int CfUnregisterSyncRoot(string syncRootPath);

    // ---------------------------------------------------------------- CF_CALLBACK_INFO lesen

    /// <summary>Die Felder von CF_CALLBACK_INFO, die wir brauchen (Abstände für 64 Bit).</summary>
    public sealed class RueckrufInfo
    {
        public long ConnectionKey;
        public long FileSize;
        public string NormalizedPath;
        public long TransferKey;
        public long RequestKey;
        public string Identitaet;

        public static RueckrufInfo Lesen(IntPtr p)
        {
            // 0 StructSize, 8 ConnectionKey, 16 CallbackContext, 24 VolumeGuidName, 32 VolumeDosName,
            // 40 VolumeSerialNumber, 48 SyncRootFileId, 56 SyncRootIdentity, 64 SyncRootIdentityLength,
            // 72 FileId, 80 FileSize, 88 FileIdentity, 96 FileIdentityLength, 104 NormalizedPath,
            // 112 TransferKey, 120 PriorityHint, 128 CorrelationVector, 136 ProcessInfo, 144 RequestKey
            int groesse = Marshal.ReadInt32(p, 0);
            var info = new RueckrufInfo
            {
                ConnectionKey = Marshal.ReadInt64(p, 8),
                FileSize = Marshal.ReadInt64(p, 80),
                NormalizedPath = Marshal.PtrToStringUni(Marshal.ReadIntPtr(p, 104)) ?? "",
                TransferKey = Marshal.ReadInt64(p, 112),
                RequestKey = groesse >= 152 ? Marshal.ReadInt64(p, 144) : 0,
            };
            IntPtr id = Marshal.ReadIntPtr(p, 88);
            int idLaenge = Marshal.ReadInt32(p, 96);
            if (id != IntPtr.Zero && idLaenge > 0)
                info.Identitaet = Marshal.PtrToStringUni(id, idLaenge / 2);
            return info;
        }
    }

    // ---------------------------------------------------------------- CfExecute

    static int Ausfuehren(int art, long connectionKey, long transferKey, long requestKey, byte[] parameter)
        => Ausfuehren(art, connectionKey, transferKey, requestKey, parameter, out _);

    static int Ausfuehren(int art, long connectionKey, long transferKey, long requestKey, byte[] parameter, out byte[] danach)
    {
        // CF_OPERATION_INFO: 0 StructSize, 4 Type, 8 ConnectionKey, 16 TransferKey,
        // 24 CorrelationVector, 32 SyncStatus, 40 RequestKey  -> 48 Byte
        IntPtr info = Marshal.AllocHGlobal(48);
        IntPtr par = Marshal.AllocHGlobal(parameter.Length);
        try
        {
            var b = new byte[48];
            BitConverter.GetBytes(48).CopyTo(b, 0);
            BitConverter.GetBytes(art).CopyTo(b, 4);
            BitConverter.GetBytes(connectionKey).CopyTo(b, 8);
            BitConverter.GetBytes(transferKey).CopyTo(b, 16);
            BitConverter.GetBytes(requestKey).CopyTo(b, 40);
            Marshal.Copy(b, 0, info, 48);
            Marshal.Copy(parameter, 0, par, parameter.Length);
            int hr = CfExecute(info, par);
            danach = new byte[parameter.Length];
            Marshal.Copy(par, danach, 0, parameter.Length);
            return hr;
        }
        finally
        {
            Marshal.FreeHGlobal(info);
            Marshal.FreeHGlobal(par);
        }
    }

    /// <summary>Daten an Windows übergeben (Datei wird gefüllt).</summary>
    public static int DatenUebertragen(RueckrufInfo i, IntPtr puffer, long versatz, long laenge, int status)
    {
        // CF_OPERATION_PARAMETERS: 0 ParamSize, 8 Flags, 12 CompletionStatus, 16 Buffer, 24 Offset, 32 Length -> 40
        var p = new byte[40];
        BitConverter.GetBytes(40).CopyTo(p, 0);
        BitConverter.GetBytes(status).CopyTo(p, 12);
        BitConverter.GetBytes(puffer.ToInt64()).CopyTo(p, 16);
        BitConverter.GetBytes(versatz).CopyTo(p, 24);
        BitConverter.GetBytes(laenge).CopyTo(p, 32);
        return Ausfuehren(OP_TRANSFER_DATA, i.ConnectionKey, i.TransferKey, i.RequestKey, p);
    }

    /// <summary>Platzhalter für den Inhalt eines Ordners übergeben.</summary>
    public static int PlatzhalterUebertragen(RueckrufInfo i, IntPtr feld, int anzahl, int status)
    {
        // 0 ParamSize, 8 Flags, 12 CompletionStatus, 16 PlaceholderTotalCount, 24 PlaceholderArray,
        // 32 PlaceholderCount, 36 EntriesProcessed -> 40
        var p = new byte[40];
        BitConverter.GetBytes(40).CopyTo(p, 0);
        BitConverter.GetBytes(TRANSFER_PLACEHOLDERS_FLAG_DISABLE_ON_DEMAND_POPULATION).CopyTo(p, 8);
        BitConverter.GetBytes(status).CopyTo(p, 12);
        BitConverter.GetBytes((long)anzahl).CopyTo(p, 16);
        // Bei 0 Einträgen erwartet Windows keinen Zeiger (sonst 0x8007017C „Cloudvorgang ungültig“)
        BitConverter.GetBytes(anzahl > 0 ? feld.ToInt64() : 0L).CopyTo(p, 24);
        BitConverter.GetBytes(anzahl).CopyTo(p, 32);
        int hr = Ausfuehren(OP_TRANSFER_PLACEHOLDERS, i.ConnectionKey, i.TransferKey, i.RequestKey, p, out var danach);
        int verarbeitet = BitConverter.ToInt32(danach, 36);
        var ergebnisse = new List<string>();
        for (int n = 0; n < anzahl && feld != IntPtr.Zero; n++)
        {
            int r = Marshal.ReadInt32(feld, n * PLATZHALTER_GROESSE + 72);
            if (r != 0) ergebnisse.Add($"#{n}: 0x{r:X8}");
        }
        Log.Text($"Platzhalter: {verarbeitet} von {anzahl} verarbeitet{(ergebnisse.Count > 0 ? ", Fehler " + string.Join(", ", ergebnisse) : "")}");
        return hr;
    }

    public static int Bestaetigen(int art, RueckrufInfo i, int status)
    {
        // ACK_DELETE / ACK_RENAME: 0 ParamSize, 8 Flags, 12 CompletionStatus -> 16
        var p = new byte[16];
        BitConverter.GetBytes(16).CopyTo(p, 0);
        BitConverter.GetBytes(status).CopyTo(p, 12);
        return Ausfuehren(art, i.ConnectionKey, i.TransferKey, i.RequestKey, p);
    }

    // ---------------------------------------------------------------- Platzhalter bauen

    public sealed class Eintrag
    {
        public string Name;
        public bool Ordner;
        public long Groesse;
        public DateTime Geaendert;
        public string Identitaet;
    }

    const int PLATZHALTER_GROESSE = 88;

    /// <summary>
    /// Baut ein Feld von CF_PLACEHOLDER_CREATE_INFO. Die Zeichenketten bleiben gültig,
    /// bis <paramref name="freigeben"/> aufgerufen wird.
    /// </summary>
    public static IntPtr PlatzhalterFeld(IReadOnlyList<Eintrag> eintraege, out Action freigeben)
    {
        var zeiger = new List<IntPtr>();
        IntPtr feld = Marshal.AllocHGlobal(Math.Max(1, eintraege.Count) * PLATZHALTER_GROESSE);
        zeiger.Add(feld);
        for (int n = 0; n < eintraege.Count; n++)
        {
            var e = eintraege[n];
            IntPtr name = Marshal.StringToHGlobalUni(e.Name);
            IntPtr id = Marshal.StringToHGlobalUni(e.Identitaet);
            zeiger.Add(name);
            zeiger.Add(id);
            long zeit = e.Geaendert.ToFileTimeUtc();
            var b = new byte[PLATZHALTER_GROESSE];
            // 0 RelativeFileName
            BitConverter.GetBytes(name.ToInt64()).CopyTo(b, 0);
            // 8 FsMetadata.BasicInfo: Creation, LastAccess, LastWrite, Change, FileAttributes
            BitConverter.GetBytes(zeit).CopyTo(b, 8);
            BitConverter.GetBytes(zeit).CopyTo(b, 16);
            BitConverter.GetBytes(zeit).CopyTo(b, 24);
            BitConverter.GetBytes(zeit).CopyTo(b, 32);
            BitConverter.GetBytes(e.Ordner ? FILE_ATTRIBUTE_DIRECTORY : FILE_ATTRIBUTE_NORMAL).CopyTo(b, 40);
            // 48 FsMetadata.FileSize
            BitConverter.GetBytes(e.Ordner ? 0L : e.Groesse).CopyTo(b, 48);
            // 56 FileIdentity, 64 FileIdentityLength (Byte, mit Endnull)
            BitConverter.GetBytes(id.ToInt64()).CopyTo(b, 56);
            BitConverter.GetBytes((e.Identitaet.Length + 1) * 2).CopyTo(b, 64);
            // 68 Flags
            BitConverter.GetBytes(PLACEHOLDER_FLAG_MARK_IN_SYNC).CopyTo(b, 68);
            Marshal.Copy(b, 0, feld + n * PLATZHALTER_GROESSE, PLATZHALTER_GROESSE);
        }
        freigeben = () => { foreach (var z in zeiger) Marshal.FreeHGlobal(z); };
        return feld;
    }

    // ---------------------------------------------------------------- Zustand einer Datei

    public enum Zustand { KeinPlatzhalter, ImAbgleich, Geaendert, Fehler }

    public static Zustand ZustandLesen(string pfad)
    {
        try
        {
            using var h = Oeffnen(pfad, false);
            IntPtr puffer = Marshal.AllocHGlobal(4096);
            try
            {
                int hr = CfGetPlaceholderInfo(h, 0, puffer, 4096, out _);
                if (hr != 0) return KeinPlatzhalterOderFehler(hr);
                // CF_PLACEHOLDER_BASIC_INFO: 0 PinState, 4 InSyncState
                return Marshal.ReadInt32(puffer, 4) == IN_SYNC_STATE_IN_SYNC ? Zustand.ImAbgleich : Zustand.Geaendert;
            }
            finally { Marshal.FreeHGlobal(puffer); }
        }
        catch { return Zustand.Fehler; }
    }

    static Zustand KeinPlatzhalterOderFehler(int hr)
    {
        // ERROR_NOT_A_CLOUD_FILE = 0x80070178
        return hr == unchecked((int)0x80070178) ? Zustand.KeinPlatzhalter : Zustand.Fehler;
    }

    public static void AlsAbgeglichenMarkieren(string pfad, string identitaet, bool istPlatzhalter)
    {
        using var h = Oeffnen(pfad, true);
        if (istPlatzhalter)
        {
            Pruefen(CfSetInSyncState(h, IN_SYNC_STATE_IN_SYNC, 0, IntPtr.Zero), "CfSetInSyncState");
            return;
        }
        IntPtr id = Marshal.StringToHGlobalUni(identitaet);
        try
        {
            Pruefen(CfConvertToPlaceholder(h, id, (uint)((identitaet.Length + 1) * 2), CONVERT_FLAG_MARK_IN_SYNC, out _, IntPtr.Zero),
                "CfConvertToPlaceholder");
        }
        finally { Marshal.FreeHGlobal(id); }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

    /// <summary>Öffnet Datei oder Ordner (FILE_FLAG_BACKUP_SEMANTICS) ohne andere Programme zu blockieren.</summary>
    public static SafeFileHandle Oeffnen(string pfad, bool schreiben)
    {
        // CfConvertToPlaceholder / CfSetInSyncState verlangen Schreibrecht (WRITE_DATA) auf dem Handle.
        const uint FILE_WRITE_DATA = 0x2, FILE_READ_ATTRIBUTES = 0x80, FILE_WRITE_ATTRIBUTES = 0x100;
        uint zugriff = schreiben ? (FILE_WRITE_DATA | FILE_READ_ATTRIBUTES | FILE_WRITE_ATTRIBUTES) : FILE_READ_ATTRIBUTES;
        var h = CreateFileW(pfad, zugriff, 7 /* lesen|schreiben|löschen teilen */, IntPtr.Zero, 3 /* OPEN_EXISTING */,
            0x02000000 /* BACKUP_SEMANTICS */, IntPtr.Zero);
        if (h.IsInvalid) throw new IOException($"Kann {pfad} nicht öffnen", Marshal.GetHRForLastWin32Error());
        return h;
    }

    public static void Pruefen(int hr, string was)
    {
        if (hr != 0) throw new InvalidOperationException($"{was} fehlgeschlagen (0x{hr:X8})");
    }
}
