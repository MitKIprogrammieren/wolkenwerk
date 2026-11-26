# Wolkenwerk für Windows

Taskleisten-App mit „Dateien auf Abruf“ (wie OneDrive): Alle NAS aus Wolkenwerk erscheinen links im Explorer unter **Wolkenwerk**. Dateien werden erst beim Öffnen geladen.

## Installieren / aktualisieren

PowerShell öffnen und einfügen:

```powershell
irm https://raw.githubusercontent.com/MitKIprogrammieren/wolkenwerk/main/windows/installieren.ps1 | iex
```

Installiert bei Bedarf das .NET 8 SDK, baut die App, legt sie nach `%LOCALAPPDATA%\Programs\Wolkenwerk` und einen Startmenü-Eintrag mit Logo an.

## Verhalten

- Ordner werden beim Öffnen von der NAS gefüllt, Dateien beim Öffnen geladen.
- Rechtsklick → „Immer auf diesem Gerät behalten“ hält Dateien offline.
- Neue oder geänderte Dateien werden hochgeladen.
- Löschen verschiebt auf der NAS in den Wolkenwerk-Papierkorb.
- Speicherorte mit „nur lesen“ lassen sich nicht ändern.
- Protokoll: `%APPDATA%\Wolkenwerk\log.txt`
