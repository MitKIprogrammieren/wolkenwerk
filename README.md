# Wolkenwerk

Eigene Cloud im Werke-/SchichtLohn-Stil – Nachbau der wichtigsten Nextcloud-Funktionen.

- **Speicherorte**: beliebig viele NAS einbinden – SMB-Freigaben (Synology, QNAP, UGREEN, Windows …) oder Ordner auf dem Server (z. B. NFS-Mounts). Gruppiert nach NAS.
- **Dateien**: Ansehen, Hochladen (auch Ordner per Drag & Drop), Umbenennen, Suche, Vorschau für Bilder, Videos, PDF, Text und STL (3D).
- **Papierkorb**: Gelöschtes landet im versteckten Ordner `.wolkenwerk-papierkorb` des Speicherorts und lässt sich wiederherstellen.
- **Freigabe-Links** (`/s/…`) mit Ablaufdatum und optionalem Passwort.
- **WebDAV** unter `/dav/` – alle Speicherorte als ein Laufwerk (Finder: „Mit Server verbinden“).
- **Anmeldung** wie bei Werke: im Heimnetz ohne Passwort, von unterwegs (z. B. Tailscale) mit Passwort.

## Betrieb (Proxmox-NUC)

```yaml
services:
  wolkenwerk:
    build:
      context: https://github.com/MitKIprogrammieren/wolkenwerk.git#main
    image: wolkenwerk:lokal
    network_mode: host
    environment:
      - PORT=8070
      - WOLKENWERK_PASSWORT=${WOLKENWERK_PASSWORT}
    volumes:
      - /opt/stacks/wolkenwerk/daten:/data
```

Zugangsdaten der NAS liegen nur in `/data/speicherorte.json` auf dem Server (Rechte 600), nie im Repo.

## Umgebungsvariablen

| Variable | Bedeutung |
|---|---|
| `PORT` | Port (Standard 8070) |
| `WOLKENWERK_PASSWORT` | Passwort für Zugriff von außerhalb des Heimnetzes; leer = keine Anmeldung |
| `WOLKENWERK_HEIMNETZ_OHNE_PASSWORT` | `1` (Standard): Heimnetz braucht kein Passwort |
| `WOLKENWERK_LINK_FOTOS` | Adresse für den Eintrag „Fotos“ (z. B. Fotowerk) |
| `WOLKENWERK_ADRESSE` | Öffentliche Adresse für Freigabe-Links |

## Geplant

- Kalender und Kontakte (CalDAV/CardDAV)
- Mac-App in der Menüleiste mit „Dateien auf Abruf“ im Finder (Ordner `mac/`)
