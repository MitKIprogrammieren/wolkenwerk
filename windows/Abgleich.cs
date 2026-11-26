using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace Wolkenwerk;

/// <summary>
/// Der eigentliche Abgleich: beantwortet die Rückrufe von Windows (Ordner füllen,
/// Datei laden, Löschen, Umbenennen) und lädt lokale Änderungen hoch.
///
/// Aufbau im Explorer:  Wolkenwerk\&lt;NAS&gt;\&lt;Speicherort&gt;\…
/// </summary>
internal sealed class Abgleich : IDisposable
{
    const int BLOCK = 4096;
    const int STUECK = 1 << 20;

    readonly string wurzel;          // C:\Users\…\Wolkenwerk
    readonly string wurzelOhneLw;    // \Users\…\Wolkenwerk
    readonly Server server;
    readonly Action<string> melde;
    readonly string befuelltDatei;

    long verbindung;
    IntPtr tabelle;
    readonly List<Cf.Rueckruf> festhalten = new();
    List<Server.Ort> orte = new();
    readonly ConcurrentDictionary<string, byte> befuellt = new(StringComparer.OrdinalIgnoreCase);
    readonly ConcurrentDictionary<string, DateTime> eigeneLoeschungen = new(StringComparer.OrdinalIgnoreCase);
    readonly ConcurrentDictionary<string, CancellationTokenSource> wartend = new(StringComparer.OrdinalIgnoreCase);
    FileSystemWatcher waechter;
    System.Threading.Timer auffrischen;

    public string Zustand { get; private set; } = "Startet …";
    public int AnzahlOrte => orte.Count;
    public int AnzahlNas => orte.Select(o => o.Nas).Distinct().Count();
    public event Action Geaendert;

    public Abgleich(string wurzel, Server server, Action<string> melde)
    {
        this.wurzel = Path.GetFullPath(wurzel).TrimEnd('\\');
        wurzelOhneLw = this.wurzel.Substring(2);
        this.server = server;
        this.melde = melde;
        befuelltDatei = Path.Combine(Einstellungen.Ordner, "befuellt.txt");
        if (File.Exists(befuelltDatei))
            foreach (var z in File.ReadAllLines(befuelltDatei)) befuellt[z] = 1;
    }

    void SetzeZustand(string z) { Zustand = z; Geaendert?.Invoke(); }

    // ------------------------------------------------------------------ Start

    public async Task StartenAsync()
    {
        orte = await server.Orte();
        Cf.Rueckruf daten = (i, p) => Sicher(() =>
        {
            var info = Cf.RueckrufInfo.Lesen(i);
            long versatz = Marshal.ReadInt64(p, 16), laenge = Marshal.ReadInt64(p, 24);
            Log.Text($"Rückruf Datei laden: {info.NormalizedPath} ab {versatz}, {laenge} Byte");
            DatenLaden(info, versatz, laenge);
        });
        Cf.Rueckruf platzhalter = (i, p) => Sicher(() =>
        {
            var info = Cf.RueckrufInfo.Lesen(i);
            Log.Text($"Rückruf Ordner füllen: '{info.NormalizedPath}' (Transfer {info.TransferKey}, Anfrage {info.RequestKey})");
            OrdnerFuellen(info);
        });
        Cf.Rueckruf loeschen = (i, p) => Sicher(() =>
        {
            var info = Cf.RueckrufInfo.Lesen(i);
            Log.Text($"Rückruf Löschen: {info.NormalizedPath}");
            BeimLoeschen(info);
        });
        Cf.Rueckruf umbenennen = (i, p) =>
        {
            var info = Cf.RueckrufInfo.Lesen(i);
            string ziel = Marshal.PtrToStringUni(Marshal.ReadIntPtr(p, 16)) ?? "";
            Log.Text($"Rückruf Umbenennen: {info.NormalizedPath} -> {ziel}");
            Sicher(() => BeimUmbenennen(info, ziel));
        };
        Cf.Rueckruf abbrechen = (i, p) => { };
        festhalten.AddRange(new[] { daten, platzhalter, loeschen, umbenennen, abbrechen });

        var eintraege = new (int art, Cf.Rueckruf r)[]
        {
            (Cf.FETCH_DATA, daten), (Cf.CANCEL_FETCH_DATA, abbrechen), (Cf.FETCH_PLACEHOLDERS, platzhalter),
            (Cf.NOTIFY_DELETE, loeschen), (Cf.NOTIFY_RENAME, umbenennen),
        };
        // CF_CALLBACK_REGISTRATION: 0 Type (4 Byte + 4 Füllung), 8 Zeiger -> 16 Byte
        tabelle = Marshal.AllocHGlobal(16 * (eintraege.Length + 1));
        for (int n = 0; n < eintraege.Length; n++)
        {
            Marshal.WriteInt32(tabelle, n * 16, eintraege[n].art);
            Marshal.WriteIntPtr(tabelle, n * 16 + 8, Marshal.GetFunctionPointerForDelegate(eintraege[n].r));
        }
        Marshal.WriteInt32(tabelle, eintraege.Length * 16, unchecked((int)Cf.NONE));
        Marshal.WriteIntPtr(tabelle, eintraege.Length * 16 + 8, IntPtr.Zero);

        int hr = await Task.Run(() =>
        {
            int r = Cf.CfConnectSyncRoot(wurzel, tabelle, IntPtr.Zero,
                Cf.CONNECT_FLAG_REQUIRE_PROCESS_INFO | Cf.CONNECT_FLAG_REQUIRE_FULL_FILE_PATH, out long k);
            verbindung = k;
            return r;
        });
        Log.Text($"CfConnectSyncRoot: 0x{hr:X8}, Schlüssel {verbindung}, Wurzel '{wurzel}' ('{wurzelOhneLw}')");
        Cf.Pruefen(hr, "CfConnectSyncRoot");

        waechter = new FileSystemWatcher(wurzel)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
            InternalBufferSize = 64 * 1024,
        };
        waechter.Created += (s, e) => Vormerken(e.FullPath);
        waechter.Changed += (s, e) => Vormerken(e.FullPath);
        waechter.Renamed += (s, e) => Vormerken(e.FullPath);
        waechter.EnableRaisingEvents = true;

        auffrischen = new System.Threading.Timer(_ => Sicher(() => Auffrischen()), null, TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(60));
        SetzeZustand("Aktuell");
    }

    void Sicher(Action a)
    {
        try { a(); }
        catch (Exception e) { Log.Fehler(e); }
    }

    // ------------------------------------------------------------------ Pfade

    /// <summary>Relativer Pfad unterhalb der Wurzel aus einem Volume-Pfad (\Users\…).</summary>
    string Relativ(string volumePfad)
    {
        if (volumePfad.Length >= 2 && volumePfad[1] == ':') volumePfad = volumePfad.Substring(2);
        if (!volumePfad.StartsWith(wurzelOhneLw, StringComparison.OrdinalIgnoreCase)) return null;
        var rest = volumePfad.Substring(wurzelOhneLw.Length);
        if (rest.Length > 0 && rest[0] != '\\') return null;
        return rest.Trim('\\');
    }

    string RelativVonVoll(string vollerPfad) => Relativ(Path.GetFullPath(vollerPfad));

    /// <summary>Ebene 0 = Wurzel, 1 = NAS, 2 = Speicherort, 3+ = darin.</summary>
    (int ebene, Server.Ort ort, string pfad, string nas) Aufloesen(string rel)
    {
        var teile = rel.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (teile.Length == 0) return (0, null, null, null);
        if (teile.Length == 1) return (1, null, null, teile[0]);
        var ort = orte.FirstOrDefault(o => !o.GanzeNas && string.Equals(o.Nas, teile[0], StringComparison.OrdinalIgnoreCase)
                                        && string.Equals(o.Name, teile[1], StringComparison.OrdinalIgnoreCase));
        if (ort != null) return (teile.Length, ort, string.Join('/', teile.Skip(2)), teile[0]);
        // „Ganze NAS“: die Freigaben liegen direkt unter dem NAS-Ordner
        var ganz = orte.FirstOrDefault(o => o.GanzeNas && string.Equals(o.Nas, teile[0], StringComparison.OrdinalIgnoreCase));
        if (ganz != null)
        {
            // Ebene 2 = Freigabe selbst (wie ein Speicherort, nicht löschbar), Ebene 3+ = darin
            return (teile.Length, ganz, string.Join('/', teile.Skip(1)), teile[0]);
        }
        return (teile.Length, null, string.Join('/', teile.Skip(2)), teile[0]);
    }

    static string Identitaet(Server.Ort ort, string pfad) => ort == null ? "ww:virtuell" : $"{ort.Id}|{pfad}";

    // ------------------------------------------------------------------ Ordner füllen

    List<Cf.Eintrag> Inhalt(string rel)
    {
        var (ebene, ort, pfad, nas) = Aufloesen(rel);
        var jetzt = DateTime.UtcNow;
        if (ebene == 0)
            return orte.Select(o => o.Nas).Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(n => new Cf.Eintrag { Name = n, Ordner = true, Geaendert = jetzt, Identitaet = "ww:nas|" + n }).ToList();
        if (ebene == 1)
        {
            var aufNas = orte.Where(o => string.Equals(o.Nas, nas, StringComparison.OrdinalIgnoreCase)).ToList();
            var liste = aufNas.Where(o => !o.GanzeNas)
                .Select(o => new Cf.Eintrag { Name = Gueltig(o.Name), Ordner = true, Geaendert = jetzt, Identitaet = Identitaet(o, "") }).ToList();
            foreach (var g in aufNas.Where(o => o.GanzeNas))
                foreach (var f in server.Liste(g.Id, "").GetAwaiter().GetResult())
                    if (!liste.Any(e => e.Name.Equals(f.Name, StringComparison.OrdinalIgnoreCase)))
                        liste.Add(new Cf.Eintrag { Name = f.Name, Ordner = true, Geaendert = jetzt, Identitaet = Identitaet(g, f.Name) });
            return liste;
        }
        if (ort == null) return new List<Cf.Eintrag>();
        return server.Liste(ort.Id, pfad).GetAwaiter().GetResult()
            .Where(e => Gueltig(e.Name) == e.Name)
            .Select(e => new Cf.Eintrag
            {
                Name = e.Name, Ordner = e.Ordner, Groesse = e.Groesse, Geaendert = e.Geaendert,
                Identitaet = Identitaet(ort, string.IsNullOrEmpty(pfad) ? e.Name : pfad + "/" + e.Name),
            }).ToList();
    }

    static string Gueltig(string name)
    {
        foreach (var z in Path.GetInvalidFileNameChars()) name = name.Replace(z, '_');
        return name.TrimEnd('.', ' ');
    }

    void OrdnerFuellen(Cf.RueckrufInfo info)
    {
        string rel = Relativ(info.NormalizedPath) ?? "";
        List<Cf.Eintrag> liste;
        try { liste = Inhalt(rel); }
        catch (Exception e)
        {
            Log.Fehler(e);
            melde($"NAS nicht erreichbar: {e.Message}");
            int fhr = Cf.PlatzhalterUebertragen(info, IntPtr.Zero, 0, Cf.STATUS_CLOUD_FILE_UNSUCCESSFUL);
            Log.Text($"Fehler an Windows gemeldet: 0x{fhr:X8}");
            return;
        }
        // Schon vorhandene Einträge (z. B. von einem früheren, abgebrochenen Versuch) überspringen,
        // sonst lehnt Windows mit 0x800700B7 ab und die Anfrage bleibt offen.
        string ordner = rel.Length == 0 ? wurzel : Path.Combine(wurzel, rel);
        int vorher = liste.Count;
        liste = liste.Where(e => !File.Exists(Path.Combine(ordner, e.Name)) && !Directory.Exists(Path.Combine(ordner, e.Name))).ToList();
        if (vorher != liste.Count) Log.Text($"Ordner '{rel}': {vorher - liste.Count} schon vorhanden, übersprungen");
        IntPtr feld = Cf.PlatzhalterFeld(liste, out var freigeben);
        try
        {
            Log.Text($"Ordner '{rel}': {liste.Count} Einträge ({string.Join(", ", liste.Take(5).Select(e => e.Name))})");
            int hr = Cf.PlatzhalterUebertragen(info, feld, liste.Count, Cf.STATUS_SUCCESS);
            Log.Text($"Platzhalter für '{rel}' übergeben: 0x{hr:X8}");
        }
        finally { freigeben(); }
        if (befuellt.TryAdd(rel, 1)) SpeichereBefuellt();
    }

    void SpeichereBefuellt()
    {
        try { File.WriteAllLines(befuelltDatei, befuellt.Keys); } catch { }
    }

    // ------------------------------------------------------------------ Datei laden

    void DatenLaden(Cf.RueckrufInfo info, long versatz, long laenge)
    {
        string rel = Relativ(info.NormalizedPath) ?? "";
        var (ebene, ort, pfad, _) = Aufloesen(rel);
        long groesse = info.FileSize;
        long ende = Math.Min(groesse, (versatz + laenge + BLOCK - 1) / BLOCK * BLOCK);
        if (ort == null || ebene < 3)
        {
            Cf.DatenUebertragen(info, IntPtr.Zero, versatz, laenge, Cf.STATUS_CLOUD_FILE_UNSUCCESSFUL);
            return;
        }
        SetzeZustand($"Lädt {Path.GetFileName(rel)} …");
        var puffer = new byte[STUECK];
        var griff = GCHandle.Alloc(puffer, GCHandleType.Pinned);
        long pos = versatz;
        try
        {
            using var strom = server.Lesen(ort.Id, pfad, versatz, Math.Max(versatz, ende - 1), CancellationToken.None).GetAwaiter().GetResult();
            while (pos < ende)
            {
                int soll = (int)Math.Min(STUECK, ende - pos), gefuellt = 0;
                while (gefuellt < soll)
                {
                    int n = strom.Read(puffer, gefuellt, soll - gefuellt);
                    if (n == 0) break;
                    gefuellt += n;
                }
                if (gefuellt == 0) throw new IOException("Verbindung zur NAS abgebrochen");
                if (gefuellt < soll && pos + gefuellt < groesse)
                    throw new IOException("Datei auf der NAS ist kürzer als erwartet");
                Cf.Pruefen(Cf.DatenUebertragen(info, griff.AddrOfPinnedObject(), pos, gefuellt, Cf.STATUS_SUCCESS), "Übertragen");
                pos += gefuellt;
            }
            melde($"↓ {Path.GetFileName(rel)}");
        }
        catch (Exception e)
        {
            Log.Fehler(e);
            Cf.DatenUebertragen(info, IntPtr.Zero, versatz, laenge, Cf.STATUS_CLOUD_FILE_UNSUCCESSFUL);
            melde($"Fehler beim Laden: {Path.GetFileName(rel)}");
        }
        finally
        {
            griff.Free();
            SetzeZustand("Aktuell");
        }
    }

    // ------------------------------------------------------------------ Löschen & Umbenennen

    void BeimLoeschen(Cf.RueckrufInfo info)
    {
        string rel = Relativ(info.NormalizedPath) ?? "";
        if (eigeneLoeschungen.TryRemove(rel, out _))
        {
            Cf.Bestaetigen(Cf.OP_ACK_DELETE, info, Cf.STATUS_SUCCESS);
            return;
        }
        var (ebene, ort, pfad, _) = Aufloesen(rel);
        if (ebene < 3 || ort == null || ort.NurLesen)
        {
            Cf.Bestaetigen(Cf.OP_ACK_DELETE, info, Cf.STATUS_CLOUD_FILE_ACCESS_DENIED);
            melde(ebene < 3 ? "NAS und Speicherorte lassen sich nur in Wolkenwerk entfernen" : $"{ort?.Name} ist schreibgeschützt");
            return;
        }
        try
        {
            server.Loeschen(ort.Id, pfad).GetAwaiter().GetResult();
            Cf.Bestaetigen(Cf.OP_ACK_DELETE, info, Cf.STATUS_SUCCESS);
            melde($"🗑 {Path.GetFileName(rel)} → Papierkorb");
            VergissBefuellt(rel);
        }
        catch (ServerFehler f) when (f.Status == 404)
        {
            Cf.Bestaetigen(Cf.OP_ACK_DELETE, info, Cf.STATUS_SUCCESS);
        }
        catch (Exception e)
        {
            Log.Fehler(e);
            Cf.Bestaetigen(Cf.OP_ACK_DELETE, info, Cf.STATUS_CLOUD_FILE_UNSUCCESSFUL);
            melde($"Löschen fehlgeschlagen: {e.Message}");
        }
    }

    void BeimUmbenennen(Cf.RueckrufInfo info, string zielVolume)
    {
        string rel = Relativ(info.NormalizedPath) ?? "";
        string zielRel = Relativ(zielVolume);
        var (ebene, ort, pfad, _) = Aufloesen(rel);
        if (ebene < 3 || ort == null || ort.NurLesen)
        {
            Cf.Bestaetigen(Cf.OP_ACK_RENAME, info, Cf.STATUS_CLOUD_FILE_ACCESS_DENIED);
            melde(ebene < 3 ? "NAS und Speicherorte lassen sich nicht umbenennen" : $"{ort?.Name} ist schreibgeschützt");
            return;
        }
        try
        {
            if (zielRel == null)
            {
                // Aus Wolkenwerk herausgeschoben (z. B. in den Windows-Papierkorb): auf der NAS in den Papierkorb
                server.Loeschen(ort.Id, pfad).GetAwaiter().GetResult();
                melde($"🗑 {Path.GetFileName(rel)} → Papierkorb");
            }
            else
            {
                var (zEbene, zOrt, zPfad, _) = Aufloesen(zielRel);
                if (zEbene < 3 || zOrt == null || zOrt.Id != ort.Id)
                {
                    Cf.Bestaetigen(Cf.OP_ACK_RENAME, info, Cf.STATUS_CLOUD_FILE_ACCESS_DENIED);
                    melde("Verschieben zwischen Speicherorten bitte per Kopieren");
                    return;
                }
                server.Umbenennen(ort.Id, pfad, zPfad).GetAwaiter().GetResult();
                melde($"✎ {Path.GetFileName(rel)} → {Path.GetFileName(zielRel)}");
            }
            Cf.Bestaetigen(Cf.OP_ACK_RENAME, info, Cf.STATUS_SUCCESS);
            VergissBefuellt(rel);
        }
        catch (Exception e)
        {
            Log.Fehler(e);
            Cf.Bestaetigen(Cf.OP_ACK_RENAME, info, Cf.STATUS_CLOUD_FILE_UNSUCCESSFUL);
            melde($"Umbenennen fehlgeschlagen: {e.Message}");
        }
    }

    void VergissBefuellt(string rel)
    {
        bool weg = false;
        foreach (var k in befuellt.Keys)
            if (k.Equals(rel, StringComparison.OrdinalIgnoreCase) || k.StartsWith(rel + "\\", StringComparison.OrdinalIgnoreCase))
                weg |= befuellt.TryRemove(k, out _);
        if (weg) SpeichereBefuellt();
    }

    // ------------------------------------------------------------------ Lokale Änderungen hochladen

    static bool Ignorieren(string name) =>
        name.StartsWith("~$") || name.StartsWith(".~") || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
        || name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase) || name.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".crdownload", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".part", StringComparison.OrdinalIgnoreCase);

    void Vormerken(string vollerPfad)
    {
        if (Ignorieren(Path.GetFileName(vollerPfad))) return;
        if (wartend.TryRemove(vollerPfad, out var alt)) alt.Cancel();
        var cts = new CancellationTokenSource();
        wartend[vollerPfad] = cts;
        Task.Delay(3000, cts.Token).ContinueWith(t =>
        {
            if (t.IsCanceled) return;
            wartend.TryRemove(vollerPfad, out _);
            Sicher(() => Hochladen(vollerPfad));
        });
    }

    void Hochladen(string voll)
    {
        bool ordner = Directory.Exists(voll);
        if (!ordner && !File.Exists(voll)) return;
        var attr = File.GetAttributes(voll);
        if (((int)attr & Cf.FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS) != 0) return; // nur Platzhalter, nichts Lokales
        var zustand = Cf.ZustandLesen(voll);
        if (zustand == Cf.Zustand.ImAbgleich || zustand == Cf.Zustand.Fehler) return;

        string rel = RelativVonVoll(voll);
        if (rel == null) return;
        var (ebene, ort, pfad, _) = Aufloesen(rel);
        if (ebene < 3 || ort == null)
        {
            melde("Dateien bitte in einen Speicherort legen, nicht direkt unter Wolkenwerk oder die NAS");
            return;
        }
        if (ort.NurLesen) { melde($"{ort.Name} ist schreibgeschützt – {Path.GetFileName(voll)} bleibt nur lokal"); return; }

        if (ordner)
        {
            server.OrdnerAnlegen(ort.Id, pfad).GetAwaiter().GetResult();
            Cf.AlsAbgeglichenMarkieren(voll, Identitaet(ort, pfad), zustand == Cf.Zustand.Geaendert);
            befuellt.TryAdd(rel, 1);
            // Inhalt eines hineinkopierten Ordners ebenfalls hochladen
            foreach (var e in Directory.EnumerateFileSystemEntries(voll)) Vormerken(e);
            return;
        }

        FileStream strom;
        try { strom = new FileStream(voll, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20); }
        catch (IOException) { Vormerken(voll); return; } // noch in Benutzung, später erneut
        SetzeZustand($"Lädt hoch: {Path.GetFileName(voll)}");
        using (strom) server.Hochladen(ort.Id, pfad, strom).GetAwaiter().GetResult();
        Cf.AlsAbgeglichenMarkieren(voll, Identitaet(ort, pfad), zustand == Cf.Zustand.Geaendert);
        melde($"↑ {Path.GetFileName(voll)}");
        SetzeZustand("Aktuell");
    }

    // ------------------------------------------------------------------ Änderungen vom Server holen

    void Auffrischen()
    {
        orte = server.Orte().GetAwaiter().GetResult();
        foreach (var rel in befuellt.Keys.ToList())
        {
            string ordner = rel.Length == 0 ? wurzel : Path.Combine(wurzel, rel);
            if (!Directory.Exists(ordner)) { befuellt.TryRemove(rel, out _); continue; }
            List<Cf.Eintrag> fern;
            try { fern = Inhalt(rel); }
            catch (Exception e) { Log.Text($"Auffrischen '{rel}': {e.Message}"); continue; }
            var lokal = new DirectoryInfo(ordner).EnumerateFileSystemInfos()
                .ToDictionary(i => i.Name, StringComparer.OrdinalIgnoreCase);

            var neu = fern.Where(f => !lokal.ContainsKey(f.Name)).ToList();
            if (neu.Count > 0)
            {
                IntPtr feld = Cf.PlatzhalterFeld(neu, out var freigeben);
                try { Cf.CfCreatePlaceholders(ordner, feld, (uint)neu.Count, 0, out _); }
                finally { freigeben(); }
                foreach (var n in neu) melde($"Neu: {n.Name}");
            }

            // Auf der NAS gelöscht: nur reine Platzhalter (ohne lokale Daten) entfernen
            var fernNamen = new HashSet<string>(fern.Select(f => f.Name), StringComparer.OrdinalIgnoreCase);
            foreach (var (name, i) in lokal)
            {
                if (fernNamen.Contains(name) || i is DirectoryInfo) continue;
                if (((int)i.Attributes & Cf.FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS) == 0) continue;
                if (Cf.ZustandLesen(i.FullName) != Cf.Zustand.ImAbgleich) continue;
                string kindRel = rel.Length == 0 ? name : rel + "\\" + name;
                eigeneLoeschungen[kindRel] = DateTime.UtcNow;
                try { i.Delete(); } catch (Exception e) { eigeneLoeschungen.TryRemove(kindRel, out _); Log.Text(e.Message); }
            }
        }
        Geaendert?.Invoke();
    }

    public void Dispose()
    {
        auffrischen?.Dispose();
        if (waechter != null) waechter.EnableRaisingEvents = false;
        if (verbindung != 0) Cf.CfDisconnectSyncRoot(verbindung);
        if (tabelle != IntPtr.Zero) Marshal.FreeHGlobal(tabelle);
    }
}
