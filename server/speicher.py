"""Speicherorte von Wolkenwerk.

Jeder Speicherort bietet dieselben Grundfunktionen (auflisten, lesen, schreiben,
Ordner anlegen, löschen, umbenennen). So können Oberfläche, WebDAV und
Mac-App mit jeder NAS gleich umgehen – egal ob lokaler Ordner oder SMB-Freigabe.
"""
import json
import os
import re
import shutil
import threading
import time

VERSTECKT = ".wolkenwerk-papierkorb"


class Fehler(Exception):
    pass


class NichtGefunden(Fehler):
    pass


def normalisieren(pfad):
    """'/a//b/./c' -> 'a/b/c'. '..' ist verboten."""
    teile = [t for t in str(pfad or "").replace("\\", "/").split("/") if t not in ("", ".")]
    if any(t == ".." for t in teile):
        raise Fehler("Ungültiger Pfad")
    return "/".join(teile)


class Eintrag:
    __slots__ = ("name", "ordner", "groesse", "geaendert")

    def __init__(self, name, ordner, groesse=0, geaendert=0.0):
        self.name = name
        self.ordner = ordner
        self.groesse = groesse
        self.geaendert = geaendert

    def als_dict(self):
        return {"name": self.name, "ordner": self.ordner,
                "groesse": self.groesse, "geaendert": self.geaendert}


class Lokal:
    """Ein Ordner im Container, z. B. ein NFS-Mount unter /mnt."""

    art = "lokal"

    def __init__(self, wurzel, nur_lesen=False):
        self.wurzel = os.path.realpath(wurzel)
        self.nur_lesen = nur_lesen

    def _p(self, pfad):
        voll = os.path.realpath(os.path.join(self.wurzel, normalisieren(pfad)))
        if voll != self.wurzel and not voll.startswith(self.wurzel + os.sep):
            raise Fehler("Pfad außerhalb des Speicherorts")
        return voll

    def erreichbar(self):
        return os.path.isdir(self.wurzel)

    def stat(self, pfad):
        try:
            s = os.stat(self._p(pfad))
        except FileNotFoundError:
            raise NichtGefunden(pfad)
        return Eintrag(os.path.basename(normalisieren(pfad)), os.path.isdir(self._p(pfad)),
                       s.st_size, s.st_mtime)

    def liste(self, pfad):
        voll = self._p(pfad)
        if not os.path.isdir(voll):
            raise NichtGefunden(pfad)
        aus = []
        with os.scandir(voll) as it:
            for e in it:
                try:
                    s = e.stat()
                    aus.append(Eintrag(e.name, e.is_dir(), s.st_size, s.st_mtime))
                except OSError:
                    continue
        return aus

    def lesen(self, pfad):
        return open(self._p(pfad), "rb")

    def schreiben(self, pfad):
        self._schreibschutz()
        return open(self._p(pfad), "wb")

    def ordner_anlegen(self, pfad):
        self._schreibschutz()
        os.makedirs(self._p(pfad), exist_ok=True)

    def loeschen(self, pfad):
        self._schreibschutz()
        voll = self._p(pfad)
        if os.path.isdir(voll):
            shutil.rmtree(voll)
        else:
            os.remove(voll)

    def umbenennen(self, alt, neu):
        self._schreibschutz()
        ziel = self._p(neu)
        os.makedirs(os.path.dirname(ziel), exist_ok=True)
        os.rename(self._p(alt), ziel)

    def frei(self):
        try:
            s = shutil.disk_usage(self.wurzel)
            return {"gesamt": s.total, "belegt": s.used}
        except OSError:
            return None

    def _schreibschutz(self):
        if self.nur_lesen:
            raise Fehler("Speicherort ist schreibgeschützt")


class SMB:
    """Eine SMB-Freigabe einer beliebigen NAS (Synology, QNAP, UGREEN, Windows …).

    Ist keine Freigabe angegeben, gilt die ganze NAS: die oberste Ebene zeigt alle
    Freigaben, auf die der Benutzer Zugriff hat.
    """

    art = "smb"

    def __init__(self, host, freigabe, benutzer, passwort, unterordner="", nur_lesen=False):
        import smbclient  # erst hier, damit lokale Tests ohne SMB laufen
        self._smb = smbclient
        self.host = host
        self.freigabe = freigabe.strip("/\\")
        self.benutzer = benutzer
        self.passwort = passwort
        self.unterordner = normalisieren(unterordner)
        self.nur_lesen = nur_lesen
        self._sperre = threading.Lock()
        self._angemeldet = False

    def _anmelden(self):
        with self._sperre:
            if not self._angemeldet:
                self._smb.register_session(self.host, username=self.benutzer,
                                           password=self.passwort, connection_timeout=8)
                self._angemeldet = True

    @property
    def ganze_nas(self):
        return not self.freigabe

    def _unc(self, pfad):
        rel = normalisieren(pfad)
        if self.ganze_nas:
            freigabe, _, rel = rel.partition("/")
            if not freigabe:
                raise Fehler("Oberste Ebene der NAS hat keinen Pfad")
        else:
            freigabe = self.freigabe
            rel = "/".join(t for t in (self.unterordner, rel) if t)
        unc = f"\\\\{self.host}\\{freigabe}"
        if rel:
            unc += "\\" + rel.replace("/", "\\")
        return unc

    def freigaben(self):
        """Alle Datei-Freigaben der NAS, die der Benutzer sehen darf."""
        from smb.SMBConnection import SMBConnection
        c = SMBConnection(self.benutzer, self.passwort, "wolkenwerk", self.host, use_ntlm_v2=True, is_direct_tcp=True)
        if not c.connect(self.host, 445, timeout=8):
            raise Fehler("Anmeldung an der NAS fehlgeschlagen")
        try:
            return sorted(f.name for f in c.listShares(timeout=15)
                          if f.type == 0 and not f.isSpecial and not f.name.endswith("$"))
        finally:
            c.close()

    def _rufe(self, fn, *args, **kw):
        self._anmelden()
        try:
            return fn(*args, **kw)
        except FileNotFoundError:
            raise
        except Exception as e:
            # Verbindung evtl. abgerissen: neu anmelden und einmal wiederholen
            if "STATUS_OBJECT_NAME_NOT_FOUND" in str(e) or "STATUS_OBJECT_PATH_NOT_FOUND" in str(e):
                raise FileNotFoundError(str(e))
            self._angemeldet = False
            try:
                self._smb.reset_connection_cache()
            except Exception:
                pass
            self._anmelden()
            return fn(*args, **kw)

    def erreichbar(self):
        try:
            if self.ganze_nas:
                return bool(self.freigaben())
            self._rufe(self._smb.stat, self._unc(""))
            return True
        except Exception:
            return False

    def stat(self, pfad):
        if self.ganze_nas and not normalisieren(pfad):
            return Eintrag("", True, 0, time.time())
        try:
            s = self._rufe(self._smb.stat, self._unc(pfad))
        except FileNotFoundError:
            raise NichtGefunden(pfad)
        import stat as st
        return Eintrag(os.path.basename(normalisieren(pfad)), st.S_ISDIR(s.st_mode),
                       s.st_size, s.st_mtime)

    def liste(self, pfad):
        if self.ganze_nas and not normalisieren(pfad):
            jetzt = time.time()
            return [Eintrag(n, True, 0, jetzt) for n in self.freigaben()]
        try:
            eintraege = self._rufe(lambda: list(self._smb.scandir(self._unc(pfad))))
        except FileNotFoundError:
            raise NichtGefunden(pfad)
        aus = []
        for e in eintraege:
            try:
                s = e.stat()
                aus.append(Eintrag(e.name, e.is_dir(), s.st_size, s.st_mtime))
            except Exception:
                continue
        return aus

    def lesen(self, pfad):
        try:
            return self._rufe(self._smb.open_file, self._unc(pfad), mode="rb")
        except FileNotFoundError:
            raise NichtGefunden(pfad)

    def schreiben(self, pfad):
        self._schreibschutz()
        return self._rufe(self._smb.open_file, self._unc(pfad), mode="wb")

    def ordner_anlegen(self, pfad):
        self._schreibschutz()
        self._rufe(self._smb.makedirs, self._unc(pfad), exist_ok=True)

    def loeschen(self, pfad):
        self._schreibschutz()
        if self.stat(pfad).ordner:
            from smbclient import shutil as smbshutil
            self._rufe(smbshutil.rmtree, self._unc(pfad))
        else:
            self._rufe(self._smb.remove, self._unc(pfad))

    def umbenennen(self, alt, neu):
        self._schreibschutz()
        eltern = normalisieren(neu).rpartition("/")[0]
        if eltern:
            self.ordner_anlegen(eltern)
        self._rufe(self._smb.rename, self._unc(alt), self._unc(neu))

    def frei(self):
        return None

    def _schreibschutz(self):
        if self.nur_lesen:
            raise Fehler("Speicherort ist schreibgeschützt")


class Speicherorte:
    """Liste der eingebundenen NAS/Ordner, gespeichert in /data/speicherorte.json.

    Passwörter liegen nur in dieser Datei auf dem Server, nie im Repo und
    nie in Antworten an die Oberfläche.
    """

    def __init__(self, datei):
        self.datei = datei
        self._sperre = threading.Lock()
        self._orte = {}
        self._backends = {}
        self.laden()

    def laden(self):
        try:
            with open(self.datei, encoding="utf-8") as f:
                liste = json.load(f)
        except FileNotFoundError:
            liste = []
        self._orte = {o["id"]: o for o in liste}
        self._backends = {}

    def _speichern(self):
        tmp = self.datei + ".neu"
        with open(tmp, "w", encoding="utf-8") as f:
            json.dump(list(self._orte.values()), f, ensure_ascii=False, indent=2)
        os.chmod(tmp, 0o600)
        os.replace(tmp, self.datei)

    @staticmethod
    def _id(name, vorhanden):
        basis = re.sub(r"[^a-z0-9]+", "-", name.lower().replace("ä", "ae").replace("ö", "oe")
                       .replace("ü", "ue").replace("ß", "ss")).strip("-") or "ort"
        kandidat, n = basis, 2
        while kandidat in vorhanden:
            kandidat, n = f"{basis}-{n}", n + 1
        return kandidat

    def oeffentlich(self, ort):
        o = {k: v for k, v in ort.items() if k != "passwort"}
        o["hat_passwort"] = bool(ort.get("passwort"))
        return o

    def alle(self):
        return [self.oeffentlich(o) for o in self._orte.values()]

    def ort(self, oid):
        if oid not in self._orte:
            raise NichtGefunden(f"Speicherort {oid}")
        return self._orte[oid]

    def backend(self, oid):
        with self._sperre:
            if oid not in self._backends:
                o = self.ort(oid)
                if o["art"] == "lokal":
                    b = Lokal(o["pfad"], o.get("nur_lesen", False))
                elif o["art"] == "smb":
                    b = SMB(o["host"], o["freigabe"], o.get("benutzer", ""), o.get("passwort", ""),
                            o.get("unterordner", ""), o.get("nur_lesen", False))
                else:
                    raise Fehler(f"Unbekannte Art {o['art']}")
                self._backends[oid] = b
            return self._backends[oid]

    def hinzufuegen(self, daten):
        art = daten.get("art")
        name = (daten.get("name") or "").strip()
        if not name:
            raise Fehler("Name fehlt")
        ort = {"name": name, "art": art, "nur_lesen": bool(daten.get("nur_lesen")),
               "nas": (daten.get("nas") or "").strip()}
        if art == "lokal":
            if not daten.get("pfad"):
                raise Fehler("Pfad fehlt")
            ort["pfad"] = daten["pfad"]
        elif art == "smb":
            if not daten.get("host"):
                raise Fehler("Adresse der NAS fehlt")
            ort.update(host=daten["host"].strip(), freigabe=(daten.get("freigabe") or "").strip(),
                       benutzer=daten.get("benutzer", ""), passwort=daten.get("passwort", ""),
                       unterordner=daten.get("unterordner", ""))
        else:
            raise Fehler("Art muss 'lokal' oder 'smb' sein")
        with self._sperre:
            ort["id"] = self._id(name, self._orte)
            ort["angelegt"] = time.time()
            self._orte[ort["id"]] = ort
            self._speichern()
        return self.oeffentlich(ort)

    def aendern(self, oid, daten):
        with self._sperre:
            o = self.ort(oid)
            for feld in ("name", "nur_lesen", "nas", "pfad", "host", "freigabe", "benutzer", "unterordner"):
                if feld in daten:
                    o[feld] = daten[feld]
            if daten.get("passwort"):
                o["passwort"] = daten["passwort"]
            self._backends.pop(oid, None)
            self._speichern()
            return self.oeffentlich(o)

    def entfernen(self, oid):
        with self._sperre:
            self._orte.pop(oid, None)
            self._backends.pop(oid, None)
            self._speichern()
