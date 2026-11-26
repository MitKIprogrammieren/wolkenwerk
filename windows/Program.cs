using System.Diagnostics;
using System.Drawing;

namespace Wolkenwerk;

internal static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        using var einmal = new Mutex(true, "Wolkenwerk-Einzelstart", out bool erster);
        if (!erster) return;
        ApplicationConfiguration.Initialize();
        Application.ThreadException += (s, e) => Log.Fehler(e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (s, e) => Log.Fehler((Exception)e.ExceptionObject);
        Application.Run(new TrayApp());
    }
}

/// <summary>Farben und Logo im SchichtLohn-/Werke-Stil.</summary>
internal static class Stil
{
    public static readonly Color Hintergrund = Color.FromArgb(0x23, 0x23, 0x26);
    public static readonly Color Flaeche = Color.FromArgb(0x2c, 0x2c, 0x30);
    public static readonly Color Flaeche2 = Color.FromArgb(0x38, 0x38, 0x3d);
    public static readonly Color Linie = Color.FromArgb(0x3c, 0x3c, 0x42);
    public static readonly Color Text = Color.FromArgb(0xe8, 0xe8, 0xea);
    public static readonly Color Grau = Color.FromArgb(0xa7, 0xa7, 0xae);
    public static readonly Color Gruen = Color.FromArgb(0x00, 0xae, 0x42);
    public static readonly Color Hellgruen = Color.FromArgb(0x19, 0xd3, 0x6b);

    public static Icon Logo(int groesse = 32)
    {
        using var s = typeof(Stil).Assembly.GetManifestResourceStream("Wolkenwerk.wolkenwerk.ico");
        return new Icon(s, groesse, groesse);
    }

    public static Button Knopf(string text, bool haupt = false)
    {
        var b = new Button
        {
            Text = text, FlatStyle = FlatStyle.Flat, ForeColor = haupt ? Color.White : Text,
            BackColor = haupt ? Gruen : Flaeche2, Height = 32, Cursor = Cursors.Hand,
            Font = new Font("Segoe UI", 9.5f),
        };
        b.FlatAppearance.BorderColor = haupt ? Gruen : Linie;
        return b;
    }
}

internal sealed class TrayApp : ApplicationContext
{
    readonly NotifyIcon symbol;
    readonly Statusfenster fenster;
    Einstellungen einst;
    Abgleich abgleich;
    readonly List<string> verlauf = new();
    readonly SynchronizationContext ui;

    public TrayApp()
    {
        ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        einst = Einstellungen.Laden();
        fenster = new Statusfenster(this);

        var menue = new ContextMenuStrip();
        menue.Items.Add("Wolkenwerk-Ordner öffnen", null, (s, e) => OrdnerOeffnen());
        menue.Items.Add("Im Browser öffnen", null, (s, e) => BrowserOeffnen());
        menue.Items.Add("Einstellungen …", null, (s, e) => Einrichten());
        var auto = new ToolStripMenuItem("Mit Windows starten") { Checked = Einstellungen.Autostart };
        auto.Click += (s, e) => { Einstellungen.Autostart = !auto.Checked; auto.Checked = Einstellungen.Autostart; };
        menue.Items.Add(auto);
        menue.Items.Add(new ToolStripSeparator());
        menue.Items.Add("Ordner von Windows abmelden", null, (s, e) => Abmelden());
        menue.Items.Add("Beenden", null, (s, e) => Beenden());

        symbol = new NotifyIcon { Icon = Stil.Logo(16), Text = "Wolkenwerk", Visible = true, ContextMenuStrip = menue };
        symbol.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) fenster.Umschalten(); };

        if (!einst.Eingerichtet) Einrichten();
        else _ = StartenAsync();
    }

    public IReadOnlyList<string> Verlauf { get { lock (verlauf) return verlauf.ToList(); } }
    public string Zustand => abgleich?.Zustand ?? "Nicht verbunden";
    public string Zusammenfassung => abgleich == null ? "" : $"{abgleich.AnzahlNas} NAS · {abgleich.AnzahlOrte} Speicherorte";

    void Melde(string text)
    {
        Log.Text(text);
        lock (verlauf)
        {
            verlauf.Insert(0, $"{DateTime.Now:HH:mm}  {text}");
            if (verlauf.Count > 8) verlauf.RemoveAt(8);
        }
        ui.Post(_ => fenster.Auffrischen(), null);
    }

    async Task StartenAsync()
    {
        abgleich?.Dispose();
        abgleich = null;
        try
        {
            await Registrierung.AnmeldenAsync(einst.Sync);
            abgleich = new Abgleich(einst.Sync, new Server(einst.Server, einst.Passwort), Melde);
            abgleich.Geaendert += () => ui.Post(_ =>
            {
                string t = "Wolkenwerk – " + abgleich?.Zustand;
                symbol.Text = t.Length > 63 ? t.Substring(0, 63) : t;
                fenster.Auffrischen();
            }, null);
            await abgleich.StartenAsync();
            Melde($"Verbunden mit {einst.Server}");
        }
        catch (Exception e)
        {
            Log.Fehler(e);
            Melde("Fehler: " + e.Message);
            symbol.ShowBalloonTip(5000, "Wolkenwerk", "Verbindung fehlgeschlagen: " + e.Message, ToolTipIcon.Warning);
        }
        fenster.Auffrischen();
    }

    public void OrdnerOeffnen() => Process.Start(new ProcessStartInfo("explorer.exe", $"\"{einst.Sync}\""));
    public void BrowserOeffnen() => Process.Start(new ProcessStartInfo(einst.Server) { UseShellExecute = true });

    public void Einrichten()
    {
        using var d = new EinstellungsDialog(einst);
        if (d.ShowDialog() != DialogResult.OK)
        {
            if (!einst.Eingerichtet)
            {
                symbol.Visible = false;
                Environment.Exit(0);
            }
            return;
        }
        bool neuerOrdner = !string.Equals(d.Ergebnis.Sync, einst.Sync, StringComparison.OrdinalIgnoreCase);
        if (neuerOrdner && einst.Eingerichtet) Registrierung.Abmelden(einst.Sync);
        einst = d.Ergebnis;
        einst.Eingerichtet = true;
        einst.Speichern();
        if (!Einstellungen.Autostart) Einstellungen.Autostart = true;
        _ = StartenAsync();
    }

    void Abmelden()
    {
        if (MessageBox.Show("Der Wolkenwerk-Ordner wird von Windows abgemeldet. Auf der NAS bleibt alles erhalten, " +
                            "nur heruntergeladene Kopien auf diesem PC bleiben als normale Dateien liegen.\n\nFortfahren?",
                "Wolkenwerk", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        abgleich?.Dispose();
        abgleich = null;
        Registrierung.Abmelden(einst.Sync);
        einst.Eingerichtet = false;
        einst.Speichern();
        Einstellungen.Autostart = false;
        Beenden();
    }

    void Beenden()
    {
        abgleich?.Dispose();
        symbol.Visible = false;
        ExitThread();
    }
}

/// <summary>Kleines Fenster über der Taskleiste (Klick auf das Symbol).</summary>
internal sealed class Statusfenster : Form
{
    readonly TrayApp app;
    readonly Label zustand = new(), zusammen = new();
    readonly ListBox liste = new();

    public Statusfenster(TrayApp app)
    {
        this.app = app;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        BackColor = Stil.Flaeche;
        ForeColor = Stil.Text;
        Font = new Font("Segoe UI", 9.5f);
        Size = new Size(340, 300);
        Padding = new Padding(14);
        Deactivate += (s, e) => Hide();

        var logo = new PictureBox { Image = Stil.Logo(32).ToBitmap(), SizeMode = PictureBoxSizeMode.Zoom, Bounds = new Rectangle(14, 14, 32, 32) };
        var titel = new Label { Text = "Wolkenwerk", Font = new Font("Segoe UI Semibold", 12.5f), AutoSize = true, Location = new Point(54, 12) };
        zustand.AutoSize = true; zustand.Location = new Point(55, 36); zustand.ForeColor = Stil.Hellgruen;
        zusammen.AutoSize = true; zusammen.Location = new Point(14, 60); zusammen.ForeColor = Stil.Grau;
        liste.Bounds = new Rectangle(14, 84, 312, 150);
        liste.BorderStyle = BorderStyle.None; liste.BackColor = Stil.Flaeche; liste.ForeColor = Stil.Grau;
        var ordner = Stil.Knopf("Ordner öffnen"); ordner.Bounds = new Rectangle(14, 252, 150, 32);
        ordner.Click += (s, e) => { Hide(); app.OrdnerOeffnen(); };
        var browser = Stil.Knopf("Im Browser", true); browser.Bounds = new Rectangle(176, 252, 150, 32);
        browser.Click += (s, e) => { Hide(); app.BrowserOeffnen(); };
        Controls.AddRange(new Control[] { logo, titel, zustand, zusammen, liste, ordner, browser });
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        using var stift = new Pen(Stil.Linie);
        e.Graphics.DrawRectangle(stift, 0, 0, Width - 1, Height - 1);
    }

    public void Auffrischen()
    {
        zustand.Text = app.Zustand;
        zustand.ForeColor = app.Zustand == "Aktuell" ? Stil.Hellgruen : Stil.Grau;
        zusammen.Text = app.Zusammenfassung;
        liste.Items.Clear();
        foreach (var v in app.Verlauf) liste.Items.Add(v);
    }

    public void Umschalten()
    {
        if (Visible) { Hide(); return; }
        Auffrischen();
        var bereich = Screen.FromPoint(Cursor.Position).WorkingArea;
        Location = new Point(bereich.Right - Width - 12, bereich.Bottom - Height - 12);
        Show();
        Activate();
    }
}

internal sealed class EinstellungsDialog : Form
{
    readonly TextBox server = new(), passwort = new(), ordner = new();
    public Einstellungen Ergebnis { get; private set; }

    public EinstellungsDialog(Einstellungen e)
    {
        Text = "Wolkenwerk einrichten";
        Icon = Stil.Logo(32);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Stil.Hintergrund;
        ForeColor = Stil.Text;
        Font = new Font("Segoe UI", 9.5f);
        ClientSize = new Size(460, 330);

        var logo = new PictureBox { Image = Stil.Logo(48).ToBitmap(), SizeMode = PictureBoxSizeMode.Zoom, Bounds = new Rectangle(20, 18, 44, 44) };
        var titel = new Label { Text = "Wolkenwerk", Font = new Font("Segoe UI Semibold", 15f), AutoSize = true, Location = new Point(74, 18) };
        var unter = new Label { Text = "Deine NAS im Explorer – Dateien auf Abruf", ForeColor = Stil.Grau, AutoSize = true, Location = new Point(76, 46) };
        Controls.AddRange(new Control[] { logo, titel, unter });

        int y = 84;
        void Feld(string beschriftung, TextBox t, string wert)
        {
            Controls.Add(new Label { Text = beschriftung, ForeColor = Stil.Grau, AutoSize = true, Location = new Point(20, y) });
            t.Text = wert; t.Bounds = new Rectangle(20, y + 20, 420, 28);
            t.BackColor = Stil.Flaeche2; t.ForeColor = Stil.Text; t.BorderStyle = BorderStyle.FixedSingle;
            Controls.Add(t);
            y += 58;
        }
        Feld("Adresse des Wolkenwerk-Servers", server, e.Server);
        Feld("Passwort (nur nötig außerhalb des Heimnetzes)", passwort, e.Passwort);
        passwort.UseSystemPasswordChar = true;
        Feld("Ordner auf diesem PC", ordner, e.Sync);

        var ok = Stil.Knopf("Verbinden", true); ok.Bounds = new Rectangle(300, y + 8, 140, 34);
        var ab = Stil.Knopf("Abbrechen"); ab.Bounds = new Rectangle(150, y + 8, 140, 34);
        ok.Click += (s, a) =>
        {
            Ergebnis = new Einstellungen { Server = server.Text.Trim(), Sync = ordner.Text.Trim(), Eingerichtet = true };
            Ergebnis.Passwort = passwort.Text;
            DialogResult = DialogResult.OK;
        };
        ab.Click += (s, a) => DialogResult = DialogResult.Cancel;
        Controls.AddRange(new Control[] { ok, ab });
        AcceptButton = ok;
        CancelButton = ab;
    }
}
