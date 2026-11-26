using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Wolkenwerk;

/// <summary>Spricht mit dem Wolkenwerk-Server auf dem NUC.</summary>
internal sealed class Server
{
    public sealed class Ort
    {
        public string Id;
        public string Name;
        public string Nas;
        public bool NurLesen;
        public bool GanzeNas;
    }

    public sealed class Eintrag
    {
        public string Name;
        public bool Ordner;
        public long Groesse;
        public DateTime Geaendert;
    }

    readonly HttpClient http;
    public string Adresse { get; }

    public Server(string adresse, string passwort)
    {
        Adresse = adresse.TrimEnd('/');
        http = new HttpClient(new SocketsHttpHandler { MaxConnectionsPerServer = 16 })
        {
            BaseAddress = new Uri(Adresse + "/"),
            Timeout = TimeSpan.FromMinutes(30),
        };
        if (!string.IsNullOrEmpty(passwort))
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes("wolkenwerk:" + passwort)));
    }

    static string Q(string s) => Uri.EscapeDataString(s ?? "");

    async Task<JsonElement> Json(HttpResponseMessage r)
    {
        var text = await r.Content.ReadAsStringAsync();
        if (!r.IsSuccessStatusCode)
        {
            string fehler = text;
            try { fehler = JsonDocument.Parse(text).RootElement.GetProperty("fehler").GetString(); } catch { }
            throw new ServerFehler((int)r.StatusCode, fehler);
        }
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    public async Task<List<Ort>> Orte()
    {
        var j = await Json(await http.GetAsync("api/orte"));
        return j.EnumerateArray().Select(o => new Ort
        {
            Id = o.GetProperty("id").GetString(),
            Name = o.GetProperty("name").GetString(),
            Nas = o.TryGetProperty("nas", out var n) && !string.IsNullOrWhiteSpace(n.GetString()) ? n.GetString() : "Weitere",
            NurLesen = o.TryGetProperty("nur_lesen", out var r) && r.ValueKind == JsonValueKind.True,
            GanzeNas = o.TryGetProperty("art", out var a) && a.GetString() == "smb"
                       && (!o.TryGetProperty("freigabe", out var f) || string.IsNullOrEmpty(f.GetString())),
        }).ToList();
    }

    public async Task<List<Eintrag>> Liste(string ort, string pfad)
    {
        var j = await Json(await http.GetAsync($"api/liste?ort={Q(ort)}&pfad={Q(pfad)}"));
        return j.GetProperty("eintraege").EnumerateArray().Select(e => new Eintrag
        {
            Name = e.GetProperty("name").GetString(),
            Ordner = e.GetProperty("ordner").GetBoolean(),
            Groesse = e.GetProperty("groesse").GetInt64(),
            Geaendert = DateTimeOffset.FromUnixTimeMilliseconds((long)(e.GetProperty("geaendert").GetDouble() * 1000)).UtcDateTime,
        }).ToList();
    }

    /// <summary>Liest einen Ausschnitt einer Datei (HTTP-Range).</summary>
    public async Task<Stream> Lesen(string ort, string pfad, long von, long bisEinschliesslich, CancellationToken abbruch)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, $"api/datei?ort={Q(ort)}&pfad={Q(pfad)}");
        req.Headers.Range = new RangeHeaderValue(von, bisEinschliesslich);
        var r = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, abbruch);
        if (!r.IsSuccessStatusCode) await Json(r);
        var s = await r.Content.ReadAsStreamAsync(abbruch);
        if (r.StatusCode == System.Net.HttpStatusCode.OK && von > 0)
        {
            // Server ohne Range-Unterstützung: bis zum Anfang vorspulen
            var muell = new byte[81920];
            long rest = von;
            while (rest > 0)
            {
                int n = await s.ReadAsync(muell.AsMemory(0, (int)Math.Min(rest, muell.Length)), abbruch);
                if (n == 0) break;
                rest -= n;
            }
        }
        return s;
    }

    public async Task Hochladen(string ort, string pfad, Stream inhalt)
    {
        var c = new StreamContent(inhalt, 1 << 20);
        c.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        await Json(await http.PutAsync($"api/hochladen?ort={Q(ort)}&pfad={Q(pfad)}", c));
    }

    Task<JsonElement> Post(string pfad, object daten) =>
        http.PostAsync(pfad, new StringContent(JsonSerializer.Serialize(daten), Encoding.UTF8, "application/json"))
            .ContinueWith(t => Json(t.Result)).Unwrap();

    public Task OrdnerAnlegen(string ort, string pfad) => Post("api/ordner", new { ort, pfad });
    public Task Loeschen(string ort, string pfad) => Post("api/loeschen", new { ort, pfad });
    public Task Umbenennen(string ort, string von, string nach) => Post("api/umbenennen", new { ort, von, nach });
}

internal sealed class ServerFehler : Exception
{
    public int Status { get; }
    public ServerFehler(int status, string text) : base(text) { Status = status; }
}
