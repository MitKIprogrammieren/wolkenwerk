# Wolkenwerk für macOS

Menüleisten-App mit „Dateien auf Abruf“ (wie iCloud Drive): Alle NAS aus Wolkenwerk erscheinen im Finder unter **Orte → Wolkenwerk**. Dateien werden erst beim Öffnen geladen.

## Installieren / aktualisieren

Terminal öffnen und einfügen:

```bash
curl -fsSL https://raw.githubusercontent.com/MitKIprogrammieren/wolkenwerk/main/mac/installieren.sh | bash
```

Voraussetzungen: Xcode (App Store) und ein Apple-Development-Zertifikat (Xcode → Einstellungen → Accounts → Apple-ID → „Manage Certificates“). Die Finder-Erweiterung muss signiert sein, sonst lädt macOS sie nicht.

## Verhalten

- Ordner werden beim Öffnen von der NAS gelesen, Dateien beim Öffnen geladen.
- Rechtsklick → „Herunterladen“ hält Dateien offline.
- Neue oder geänderte Dateien werden hochgeladen, Löschen verschiebt auf der NAS in den Wolkenwerk-Papierkorb.
- Speicherorte mit „nur lesen“ lassen sich nicht ändern.
- Änderungen von anderen Geräten: „Neu laden“ in der Menüleiste (automatisch alle 15 Minuten).
- Protokoll: Konsole.app → Suche „de.mitkiprogrammieren.wolkenwerk“.
