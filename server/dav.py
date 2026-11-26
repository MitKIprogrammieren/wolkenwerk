"""WebDAV-Zugang: alle Speicherorte als ein Laufwerk.

/dav/            -> Liste der Speicherorte (DsCLoud-RC, DS1819-Cloud, …)
/dav/<ort>/a/b   -> Datei oder Ordner im Speicherort
Damit lassen sich Finder, Windows-Explorer und die Mac-App anbinden.
"""
import io
import mimetypes
import time

from wsgidav import util
from wsgidav.dav_error import HTTP_FORBIDDEN, HTTP_NOT_FOUND, DAVError
from wsgidav.dav_provider import DAVCollection, DAVNonCollection, DAVProvider

from speicher import VERSTECKT, Fehler, NichtGefunden, normalisieren


def _teilen(pfad):
    p = normalisieren(pfad)
    ort, _, rest = p.partition("/")
    return ort, rest


class _Schreiber(io.RawIOBase):
    """Leitet Schreiben an den Speicherort weiter und meldet das Ende."""

    def __init__(self, ziel, fertig):
        self._ziel = ziel
        self._fertig = fertig

    def writable(self):
        return True

    def write(self, b):
        return self._ziel.write(b)

    def close(self):
        if not self.closed:
            self._ziel.close()
            self._fertig()
        super().close()


class Wurzel(DAVCollection):
    def __init__(self, path, environ, orte):
        super().__init__(path, environ)
        self.orte = orte

    def get_member_names(self):
        return [o["id"] for o in self.orte.alle()]

    def get_member(self, name):
        return self.provider.get_resource_inst("/" + name, self.environ)

    def get_display_info(self):
        return {"type": "Speicherorte"}

    def create_collection(self, name):
        raise DAVError(HTTP_FORBIDDEN, "Speicherorte werden in Wolkenwerk angelegt")

    def create_empty_resource(self, name):
        raise DAVError(HTTP_FORBIDDEN)

    def delete(self):
        raise DAVError(HTTP_FORBIDDEN)


class _Basis:
    def _init(self, orte, oid, rel, eintrag):
        self.orte = orte
        self.oid = oid
        self.rel = rel
        self.eintrag = eintrag
        self.b = orte.backend(oid)
        self.name = eintrag.name or orte.ort(oid)["name"]

    def get_display_name(self):
        if not self.rel:
            return self.orte.ort(self.oid)["name"]
        return self.eintrag.name

    def get_creation_date(self):
        return self.eintrag.geaendert

    def get_last_modified(self):
        return self.eintrag.geaendert

    def _schutz(self):
        if self.b.nur_lesen:
            raise DAVError(HTTP_FORBIDDEN, "schreibgeschützt")

    def _ziel(self, dest_path):
        oid, rel = _teilen(dest_path)
        if oid != self.oid:
            raise DAVError(HTTP_FORBIDDEN, "Verschieben zwischen Speicherorten geht über Kopieren")
        return rel

    def support_recursive_move(self, dest_path):
        return _teilen(dest_path)[0] == self.oid

    def move_recursive(self, dest_path):
        self._schutz()
        self.b.umbenennen(self.rel, self._ziel(dest_path))

    def delete(self):
        self._schutz()
        self.b.loeschen(self.rel)
        self.remove_all_properties(recursive=True)
        self.remove_all_locks(recursive=True)


class Ordner(_Basis, DAVCollection):
    def __init__(self, path, environ, orte, oid, rel, eintrag):
        DAVCollection.__init__(self, path, environ)
        self._init(orte, oid, rel, eintrag)

    def get_member_names(self):
        return [e.name for e in self.b.liste(self.rel) if not e.name.startswith(VERSTECKT)]

    def get_member(self, name):
        return self.provider.get_resource_inst(util.join_uri(self.path, name), self.environ)

    def create_empty_resource(self, name):
        self._schutz()
        rel = "/".join(t for t in (self.rel, name) if t)
        self.b.schreiben(rel).close()
        return self.provider.get_resource_inst(util.join_uri(self.path, name), self.environ)

    def create_collection(self, name):
        self._schutz()
        self.b.ordner_anlegen("/".join(t for t in (self.rel, name) if t))

    def copy_move_single(self, dest_path, *, is_move):
        self._schutz()
        oid, rel = _teilen(dest_path)
        self.orte.backend(oid).ordner_anlegen(rel)

    def delete(self):
        if not self.rel:
            raise DAVError(HTTP_FORBIDDEN, "Speicherort selbst kann nicht gelöscht werden")
        _Basis.delete(self)


class Datei(_Basis, DAVNonCollection):
    def __init__(self, path, environ, orte, oid, rel, eintrag):
        DAVNonCollection.__init__(self, path, environ)
        self._init(orte, oid, rel, eintrag)

    def get_content_length(self):
        return self.eintrag.groesse

    def get_content_type(self):
        return mimetypes.guess_type(self.name)[0] or "application/octet-stream"

    def get_etag(self):
        return f"{int(self.eintrag.geaendert * 1000):x}-{self.eintrag.groesse:x}"

    def support_etag(self):
        return True

    def support_ranges(self):
        return True

    def get_content(self):
        return self.b.lesen(self.rel)

    def begin_write(self, *, content_type=None):
        self._schutz()
        return _Schreiber(self.b.schreiben(self.rel), lambda: None)

    def copy_move_single(self, dest_path, *, is_move):
        self._schutz()
        oid, rel = _teilen(dest_path)
        ziel = self.orte.backend(oid)
        with self.b.lesen(self.rel) as q, ziel.schreiben(rel) as z:
            while True:
                stueck = q.read(1 << 20)
                if not stueck:
                    break
                z.write(stueck)


class WolkenProvider(DAVProvider):
    def __init__(self, orte):
        super().__init__()
        self.orte = orte
        self.readonly = False

    def is_readonly(self):
        return False

    def get_resource_inst(self, path, environ):
        self._count_get_resource_inst += 1
        try:
            oid, rel = _teilen(path)
        except Fehler:
            raise DAVError(HTTP_FORBIDDEN)
        if not oid:
            return Wurzel("/", environ, self.orte)
        if rel.split("/")[0].startswith(VERSTECKT):
            return None
        try:
            b = self.orte.backend(oid)
            e = b.stat(rel)
        except NichtGefunden:
            return None
        if e.ordner:
            return Ordner(path, environ, self.orte, oid, rel, e)
        return Datei(path, environ, self.orte, oid, rel, e)
