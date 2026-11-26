"""Wolkenwerk – eigene Cloud im Werke-Stil.

Oberfläche, Datei-API, WebDAV (/dav), Freigabe-Links (/s/…) und Papierkorb
über beliebig viele Speicherorte (lokale Ordner und SMB-Freigaben jeder NAS).
"""
import hashlib
import hmac
import html
import ipaddress
import json
import mimetypes
import os
import secrets
import threading
import time
import urllib.parse
from http.cookies import SimpleCookie

from speicher import VERSTECKT, Fehler, NichtGefunden, Speicherorte, normalisieren

VERSION = "0.1.0"
HIER = os.path.dirname(os.path.abspath(__file__))
WEB = os.path.join(os.path.dirname(HIER), "web")
DATEN = os.environ.get("WOLKENWERK_DATEN", "/data")
PORT = int(os.environ.get("PORT", "8070"))
PASSWORT = os.environ.get("WOLKENWERK_PASSWORT", "")
HEIMNETZ_FREI = os.environ.get("WOLKENWERK_HEIMNETZ_OHNE_PASSWORT", "1") == "1"
LINK_FOTOS = os.environ.get("WOLKENWERK_LINK_FOTOS", "")
OEFFENTLICHE_ADRESSE = os.environ.get("WOLKENWERK_ADRESSE", "").rstrip("/")
HEIMNETZE = [ipaddress.ip_network(n) for n in
             ("127.0.0.0/8", "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "::1/128")]

os.makedirs(DATEN, exist_ok=True)


def _geheimnis():
    p = os.path.join(DATEN, "geheim")
    if not os.path.exists(p):
        with open(p, "w") as f:
            f.write(secrets.token_hex(32))
        os.chmod(p, 0o600)
    return open(p).read().strip().encode()


GEHEIM = _geheimnis()
ORTE = Speicherorte(os.path.join(DATEN, "speicherorte.json"))


class JsonDatei:
    def __init__(self, name, leer):
        self.p = os.path.join(DATEN, name)
        self.sperre = threading.Lock()
        try:
            self.daten = json.load(open(self.p, encoding="utf-8"))
        except FileNotFoundError:
            self.daten = leer

    def speichern(self):
        tmp = self.p + ".neu"
        with open(tmp, "w", encoding="utf-8") as f:
            json.dump(self.daten, f, ensure_ascii=False, indent=2)
        os.replace(tmp, self.p)


FREIGABEN = JsonDatei("freigaben.json", {})
PAPIERKORB = JsonDatei("papierkorb.json", {})


# ---------------------------------------------------------------- Anmeldung

def _sitzung():
    return hmac.new(GEHEIM, b"angemeldet", hashlib.sha256).hexdigest()


def _im_heimnetz(environ):
    try:
        ip = ipaddress.ip_address(environ.get("REMOTE_ADDR", ""))
        return any(ip in n for n in HEIMNETZE)
    except ValueError:
        return False


def _cookie(environ, name):
    c = SimpleCookie(environ.get("HTTP_COOKIE", ""))
    return c[name].value if name in c else None


def angemeldet(environ):
    if not PASSWORT:
        return True
    if HEIMNETZ_FREI and _im_heimnetz(environ):
        return True
    if hmac.compare_digest(_cookie(environ, "wolkenwerk") or "", _sitzung()):
        return True
    auth = environ.get("HTTP_AUTHORIZATION", "")
    if auth.startswith("Basic "):
        import base64
        try:
            _, _, pw = base64.b64decode(auth[6:]).decode().partition(":")
            return hmac.compare_digest(pw, PASSWORT)
        except Exception:
            return False
    return False


# ---------------------------------------------------------------- Helfer

class Antwort(Exception):
    def __init__(self, status, daten):
        self.status = status
        self.daten = daten


def json_antwort(start, daten, status="200 OK", kopf=()):
    body = json.dumps(daten, ensure_ascii=False).encode()
    start(status, [("Content-Type", "application/json; charset=utf-8"),
                   ("Content-Length", str(len(body))), ("Cache-Control", "no-store"), *kopf])
    return [body]


def koerper(environ):
    n = int(environ.get("CONTENT_LENGTH") or 0)
    if not n:
        return {}
    return json.loads(environ["wsgi.input"].read(n) or b"{}")


def abfrage(environ):
    return {k: v[0] for k, v in urllib.parse.parse_qs(environ.get("QUERY_STRING", "")).items()}


def datei_streamen(start, b, rel, herunterladen=False, name=None, environ=None):
    e = b.stat(rel)
    if e.ordner:
        raise Antwort("400 Bad Request", {"fehler": "Das ist ein Ordner"})
    name = name or e.name
    art = mimetypes.guess_type(name)[0] or "application/octet-stream"
    dispo = "attachment" if herunterladen else "inline"
    anfang, ende, status = 0, e.groesse - 1, "200 OK"
    bereich = (environ or {}).get("HTTP_RANGE", "")
    if bereich.startswith("bytes=") and e.groesse:
        von, _, bis = bereich[6:].split(",")[0].partition("-")
        try:
            if von:
                anfang = int(von)
                ende = min(int(bis), e.groesse - 1) if bis else e.groesse - 1
            else:
                anfang = max(0, e.groesse - int(bis))
            if anfang <= ende:
                status = "206 Partial Content"
            else:
                anfang, ende = 0, e.groesse - 1
        except ValueError:
            anfang, ende = 0, e.groesse - 1
    laenge = max(0, ende - anfang + 1)
    kopf = [("Content-Type", art), ("Content-Length", str(laenge)), ("Accept-Ranges", "bytes"),
            ("Content-Disposition", f"{dispo}; filename*=UTF-8''{urllib.parse.quote(name)}"),
            ("Cache-Control", "private, max-age=60")]
    if status.startswith("206"):
        kopf.append(("Content-Range", f"bytes {anfang}-{ende}/{e.groesse}"))
    f = b.lesen(rel)
    if anfang:
        f.seek(anfang)
    start(status, kopf)

    def stuecke():
        rest = laenge
        try:
            while rest > 0:
                s = f.read(min(rest, 1 << 20))
                if not s:
                    break
                rest -= len(s)
                yield s
        finally:
            f.close()
    return stuecke()


def _pfad_join(*teile):
    return "/".join(t for t in (normalisieren(x) for x in teile) if t)


# ---------------------------------------------------------------- Papierkorb

def in_papierkorb(oid, rel):
    rel = normalisieren(rel)
    if not rel:
        raise Fehler("Speicherort selbst kann nicht gelöscht werden")
    b = ORTE.backend(oid)
    # Bei „ganze NAS“ liegt der Papierkorb in der jeweiligen Freigabe
    basis = ""
    if getattr(b, "ganze_nas", False):
        basis, _, rest = rel.partition("/")
        if not rest:
            raise Fehler("Freigaben der NAS lassen sich nur in DSM löschen")
        basis += "/"
    e = b.stat(rel)
    kid = time.strftime("%Y%m%d-%H%M%S-") + secrets.token_hex(3)
    korb = f"{basis}{VERSTECKT}/{kid}"
    b.umbenennen(rel, f"{korb}/{e.name}")
    with PAPIERKORB.sperre:
        PAPIERKORB.daten[kid] = {"id": kid, "ort": oid, "pfad": rel, "name": e.name, "korb": korb,
                                 "ordner": e.ordner, "groesse": e.groesse, "geloescht": time.time()}
        PAPIERKORB.speichern()


def aus_papierkorb(kid):
    with PAPIERKORB.sperre:
        k = PAPIERKORB.daten.get(kid)
        if not k:
            raise NichtGefunden(kid)
        b = ORTE.backend(k["ort"])
        ziel = k["pfad"]
        try:
            b.stat(ziel)
            stamm, punkt, endung = ziel.rpartition(".")
            ziel = f"{stamm} (wiederhergestellt).{endung}" if punkt and not k["ordner"] else ziel + " (wiederhergestellt)"
        except NichtGefunden:
            pass
        korb = k.get("korb", f"{VERSTECKT}/{kid}")
        b.umbenennen(f"{korb}/{k['name']}", ziel)
        try:
            b.loeschen(korb)
        except Exception:
            pass
        del PAPIERKORB.daten[kid]
        PAPIERKORB.speichern()


def papierkorb_leeren(kid):
    with PAPIERKORB.sperre:
        k = PAPIERKORB.daten.get(kid)
        if not k:
            raise NichtGefunden(kid)
        ORTE.backend(k["ort"]).loeschen(k.get("korb", f"{VERSTECKT}/{kid}"))
        del PAPIERKORB.daten[kid]
        PAPIERKORB.speichern()


# ---------------------------------------------------------------- Suche

def suchen(oid, wort, start_pfad="", grenze_s=8.0, max_treffer=300):
    b = ORTE.backend(oid)
    wort = wort.lower()
    ende = time.time() + grenze_s
    treffer, stapel, fertig = [], [normalisieren(start_pfad)], True
    while stapel:
        if time.time() > ende or len(treffer) >= max_treffer:
            fertig = False
            break
        ordner = stapel.pop()
        try:
            eintraege = b.liste(ordner)
        except Exception:
            continue
        for e in eintraege:
            if e.name.startswith(VERSTECKT) or e.name.startswith("@") or e.name == "#recycle":
                continue
            rel = _pfad_join(ordner, e.name)
            if wort in e.name.lower():
                d = e.als_dict()
                d["pfad"] = rel
                treffer.append(d)
            if e.ordner:
                stapel.append(rel)
    return {"treffer": treffer, "vollstaendig": fertig}


# ---------------------------------------------------------------- API

def api(environ, start, pfad):
    m = environ["REQUEST_METHOD"]
    q = abfrage(environ)

    if pfad == "/api/gesund":
        return json_antwort(start, {"ok": True, "version": VERSION})

    if pfad == "/api/status":
        return json_antwort(start, {"version": VERSION, "angemeldet": angemeldet(environ),
                                    "link_fotos": LINK_FOTOS})

    if pfad == "/api/anmelden" and m == "POST":
        pw = koerper(environ).get("passwort", "")
        if PASSWORT and hmac.compare_digest(pw, PASSWORT):
            return json_antwort(start, {"ok": True}, kopf=[(
                "Set-Cookie", f"wolkenwerk={_sitzung()}; Path=/; Max-Age=2592000; HttpOnly; SameSite=Lax")])
        raise Antwort("403 Forbidden", {"fehler": "Passwort falsch"})

    if not angemeldet(environ):
        raise Antwort("401 Unauthorized", {"fehler": "Anmeldung nötig"})

    # --- Speicherorte
    if pfad == "/api/orte":
        if m == "GET":
            return json_antwort(start, ORTE.alle())
        if m == "POST":
            return json_antwort(start, ORTE.hinzufuegen(koerper(environ)))
    if pfad.startswith("/api/orte/"):
        oid, _, extra = pfad[len("/api/orte/"):].partition("/")
        if extra == "pruefen":
            b = ORTE.backend(oid)
            ok = b.erreichbar()
            return json_antwort(start, {"erreichbar": ok, "speicher": b.frei() if ok else None})
        if m == "PUT":
            return json_antwort(start, ORTE.aendern(oid, koerper(environ)))
        if m == "DELETE":
            ORTE.entfernen(oid)
            return json_antwort(start, {"ok": True})

    # --- Dateien
    if pfad == "/api/liste":
        b = ORTE.backend(q["ort"])
        eintraege = [e.als_dict() for e in b.liste(q.get("pfad", ""))
                     if not e.name.startswith(VERSTECKT)]
        if q.get("versteckte") != "1":
            eintraege = [e for e in eintraege if not e["name"].startswith((".", "@", "#recycle"))]
        return json_antwort(start, {"eintraege": eintraege, "nur_lesen": b.nur_lesen})

    if pfad == "/api/datei":
        return datei_streamen(start, ORTE.backend(q["ort"]), q["pfad"], q.get("laden") == "1", environ=environ)

    if pfad == "/api/hochladen" and m in ("PUT", "POST"):
        b = ORTE.backend(q["ort"])
        rel = normalisieren(q["pfad"])
        eltern = rel.rpartition("/")[0]
        if eltern:
            b.ordner_anlegen(eltern)
        rest = int(environ.get("CONTENT_LENGTH") or 0)
        eingang = environ["wsgi.input"]
        with b.schreiben(rel) as z:
            while rest > 0:
                s = eingang.read(min(rest, 1 << 20))
                if not s:
                    break
                z.write(s)
                rest -= len(s)
        return json_antwort(start, {"ok": True})

    if pfad == "/api/ordner" and m == "POST":
        d = koerper(environ)
        ORTE.backend(d["ort"]).ordner_anlegen(d["pfad"])
        return json_antwort(start, {"ok": True})

    if pfad == "/api/umbenennen" and m == "POST":
        d = koerper(environ)
        ORTE.backend(d["ort"]).umbenennen(d["von"], d["nach"])
        return json_antwort(start, {"ok": True})

    if pfad == "/api/loeschen" and m == "POST":
        d = koerper(environ)
        for p in d.get("pfade") or [d["pfad"]]:
            in_papierkorb(d["ort"], p)
        return json_antwort(start, {"ok": True})

    if pfad == "/api/suche":
        return json_antwort(start, suchen(q["ort"], q.get("q", ""), q.get("pfad", "")))

    # --- Papierkorb
    if pfad == "/api/papierkorb":
        liste = sorted(PAPIERKORB.daten.values(), key=lambda k: -k["geloescht"])
        return json_antwort(start, liste)
    if pfad == "/api/papierkorb/wiederherstellen" and m == "POST":
        aus_papierkorb(koerper(environ)["id"])
        return json_antwort(start, {"ok": True})
    if pfad == "/api/papierkorb/endgueltig" and m == "POST":
        d = koerper(environ)
        ids = d.get("ids") or list(PAPIERKORB.daten.keys())
        for kid in ids:
            papierkorb_leeren(kid)
        return json_antwort(start, {"ok": True, "geloescht": len(ids)})

    # --- Freigaben
    if pfad == "/api/freigaben":
        if m == "GET":
            liste = sorted(FREIGABEN.daten.values(), key=lambda f: -f["erstellt"])
            return json_antwort(start, [{k: v for k, v in f.items() if k != "passwort_hash"}
                                        | {"hat_passwort": bool(f.get("passwort_hash"))} for f in liste])
        if m == "POST":
            d = koerper(environ)
            b = ORTE.backend(d["ort"])
            e = b.stat(d["pfad"])
            token = secrets.token_urlsafe(9)
            tage = int(d.get("tage") or 0)
            f = {"token": token, "ort": d["ort"], "pfad": normalisieren(d["pfad"]), "name": e.name,
                 "ordner": e.ordner, "erstellt": time.time(),
                 "ablauf": time.time() + tage * 86400 if tage else None, "abrufe": 0}
            if d.get("passwort"):
                f["passwort_hash"] = hashlib.sha256(GEHEIM + d["passwort"].encode()).hexdigest()
            with FREIGABEN.sperre:
                FREIGABEN.daten[token] = f
                FREIGABEN.speichern()
            basis = OEFFENTLICHE_ADRESSE or f"{environ.get('wsgi.url_scheme', 'http')}://{environ.get('HTTP_HOST')}"
            return json_antwort(start, {"token": token, "url": f"{basis}/s/{token}"})
    if pfad.startswith("/api/freigaben/") and m == "DELETE":
        with FREIGABEN.sperre:
            FREIGABEN.daten.pop(pfad.rsplit("/", 1)[1], None)
            FREIGABEN.speichern()
        return json_antwort(start, {"ok": True})

    raise Antwort("404 Not Found", {"fehler": "Unbekannte Adresse"})


# ---------------------------------------------------------------- Freigabe-Seite

def _groesse(n):
    for einheit in ("B", "KB", "MB", "GB", "TB"):
        if n < 1024 or einheit == "TB":
            return f"{n:.0f} {einheit}" if einheit == "B" else f"{n:.1f} {einheit}".replace(".", ",")
        n /= 1024


def freigabe(environ, start, rest):
    token, _, unter = rest.partition("/")
    f = FREIGABEN.daten.get(token)
    if not f or (f.get("ablauf") and f["ablauf"] < time.time()):
        return seite(start, "Link abgelaufen", "<p>Dieser Link gilt nicht mehr.</p>", "404 Not Found")
    if f.get("passwort_hash"):
        if environ["REQUEST_METHOD"] == "POST":
            n = int(environ.get("CONTENT_LENGTH") or 0)
            pw = urllib.parse.parse_qs(environ["wsgi.input"].read(n).decode()).get("passwort", [""])[0]
            if hmac.compare_digest(hashlib.sha256(GEHEIM + pw.encode()).hexdigest(), f["passwort_hash"]):
                start("303 See Other", [("Location", f"/s/{token}"), (
                    "Set-Cookie", f"ww_{token}={f['passwort_hash'][:24]}; Path=/s/{token}; HttpOnly; SameSite=Lax")])
                return [b""]
        if _cookie(environ, f"ww_{token}") != f["passwort_hash"][:24]:
            return seite(start, f["name"], '<form method="post"><p>Dieser Link ist geschützt.</p>'
                         '<input type="password" name="passwort" placeholder="Passwort" autofocus>'
                         '<button>Öffnen</button></form>')
    b = ORTE.backend(f["ort"])
    q = abfrage(environ)
    unterpfad = normalisieren(q.get("pfad", ""))
    rel = _pfad_join(f["pfad"], unterpfad) if f["ordner"] else f["pfad"]
    if unter == "laden":
        with FREIGABEN.sperre:
            f["abrufe"] = f.get("abrufe", 0) + 1
            FREIGABEN.speichern()
        return datei_streamen(start, b, rel, herunterladen=q.get("ansehen") != "1")
    if not f["ordner"]:
        e = b.stat(rel)
        inhalt = (f'<div class="datei"><div class="name">{html.escape(e.name)}</div>'
                  f'<div class="klein">{_groesse(e.groesse)}</div></div>'
                  f'<a class="knopf" href="/s/{token}/laden">Herunterladen</a>')
        return seite(start, e.name, inhalt)
    zeilen = []
    if unterpfad:
        hoch = unterpfad.rpartition("/")[0]
        zeilen.append(f'<a class="zeile" href="/s/{token}?pfad={urllib.parse.quote(hoch)}">⬑ Zurück</a>')
    for e in sorted(b.liste(rel), key=lambda e: (not e.ordner, e.name.lower())):
        if e.name.startswith((".", "@", "#recycle", VERSTECKT)):
            continue
        p = urllib.parse.quote(_pfad_join(unterpfad, e.name))
        if e.ordner:
            zeilen.append(f'<a class="zeile" href="/s/{token}?pfad={p}">📁 {html.escape(e.name)}</a>')
        else:
            zeilen.append(f'<a class="zeile" href="/s/{token}/laden?pfad={p}">{html.escape(e.name)}'
                          f'<span class="klein">{_groesse(e.groesse)}</span></a>')
    return seite(start, f["name"], "".join(zeilen) or "<p>Ordner ist leer.</p>")


def seite(start, titel, inhalt, status="200 OK"):
    logo = open(os.path.join(WEB, "logo.svg"), encoding="utf-8").read()
    body = f"""<!doctype html><html lang="de"><head><meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1"><title>{html.escape(titel)} · Wolkenwerk</title>
<link rel="icon" href="/logo.svg"><style>
body{{margin:0;background:#232326;color:#e8e8ea;font:15px/1.5 -apple-system,system-ui,sans-serif;display:flex;justify-content:center;padding:40px 16px}}
.karte{{background:#2c2c30;border:1px solid #3c3c42;border-radius:16px;padding:24px;width:100%;max-width:520px}}
.kopf{{display:flex;align-items:center;gap:10px;margin-bottom:20px;font-weight:600}}.kopf svg{{width:32px;height:32px}}
.zeile{{display:flex;justify-content:space-between;padding:10px 4px;border-top:1px solid #3c3c42;color:#e8e8ea;text-decoration:none}}
.zeile:hover{{color:#19d36b}}.klein{{color:#a7a7ae;font-size:13px}}.name{{font-size:18px;word-break:break-all}}
.knopf,button{{display:inline-block;margin-top:18px;background:#00ae42;color:#fff;border:0;border-radius:10px;padding:10px 18px;font:inherit;text-decoration:none;cursor:pointer}}
input{{width:100%;box-sizing:border-box;margin-top:10px;background:#38383d;border:1px solid #3c3c42;color:#e8e8ea;border-radius:10px;padding:10px;font:inherit}}
</style></head><body><div class="karte"><div class="kopf">{logo}<span>Wolkenwerk</span></div>{inhalt}</div></body></html>"""
    daten = body.encode()
    start(status, [("Content-Type", "text/html; charset=utf-8"), ("Content-Length", str(len(daten)))])
    return [daten]


# ---------------------------------------------------------------- WebDAV

def _dav_app():
    from wsgidav.wsgidav_app import WsgiDAVApp
    from dav import WolkenProvider
    return WsgiDAVApp({
        "provider_mapping": {"/": WolkenProvider(ORTE)},
        "mount_path": "/dav",
        "simple_dc": {"user_mapping": {"*": True}},
        "http_authenticator": {"accept_basic": True, "accept_digest": False, "default_to_digest": False},
        "lock_storage": True,
        "property_manager": True,
        "dir_browser": {"enable": False},
        "logging": {"enable": False},
        "verbose": 1,
    })


DAV = _dav_app()


# ---------------------------------------------------------------- Einstieg

STATISCH = {"/": ("index.html", "text/html; charset=utf-8"),
            "/logo.svg": ("logo.svg", "image/svg+xml"),
            "/manifest.json": ("manifest.json", "application/manifest+json")}


def app(environ, start):
    pfad = environ.get("PATH_INFO", "/") or "/"
    try:
        if pfad == "/dav" or pfad.startswith("/dav/"):
            if not angemeldet(environ):
                start("401 Unauthorized", [("WWW-Authenticate", 'Basic realm="Wolkenwerk"'),
                                           ("Content-Length", "0")])
                return [b""]
            environ["SCRIPT_NAME"] = environ.get("SCRIPT_NAME", "") + "/dav"
            environ["PATH_INFO"] = pfad[4:] or "/"
            return DAV(environ, start)
        if pfad.startswith("/s/"):
            return freigabe(environ, start, pfad[3:])
        if pfad.startswith("/api/"):
            return api(environ, start, pfad)
        if pfad in STATISCH:
            datei, art = STATISCH[pfad]
            daten = open(os.path.join(WEB, datei), "rb").read()
            start("200 OK", [("Content-Type", art), ("Content-Length", str(len(daten))),
                             ("Cache-Control", "no-cache")])
            return [daten]
        raise Antwort("404 Not Found", {"fehler": "Nicht gefunden"})
    except Antwort as a:
        return json_antwort(start, a.daten, a.status)
    except NichtGefunden as e:
        return json_antwort(start, {"fehler": f"Nicht gefunden: {e}"}, "404 Not Found")
    except Fehler as e:
        return json_antwort(start, {"fehler": str(e)}, "400 Bad Request")
    except KeyError as e:
        return json_antwort(start, {"fehler": f"Angabe fehlt: {e}"}, "400 Bad Request")
    except PermissionError:
        return json_antwort(start, {"fehler": "Keine Berechtigung auf der NAS"}, "403 Forbidden")
    except Exception as e:  # noqa: BLE001
        import traceback
        traceback.print_exc()
        return json_antwort(start, {"fehler": f"{type(e).__name__}: {e}"}, "500 Internal Server Error")


def main():
    from cheroot import wsgi
    server = wsgi.Server(("0.0.0.0", PORT), app, numthreads=24, request_queue_size=64)
    server.max_request_body_size = 0
    print(f"Wolkenwerk {VERSION} läuft auf Port {PORT}, Daten in {DATEN}", flush=True)
    try:
        server.start()
    except KeyboardInterrupt:
        server.stop()


if __name__ == "__main__":
    main()
