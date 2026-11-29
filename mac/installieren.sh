#!/bin/bash
# Wolkenwerk für macOS – installieren oder aktualisieren
# Aufruf (Terminal):
#   curl -fsSL https://raw.githubusercontent.com/MitKIprogrammieren/wolkenwerk/main/mac/installieren.sh | bash
set -euo pipefail

G=$'\033[32m'; D=$'\033[2;32m'; W=$'\033[1;37m'; R=$'\033[0m'; GR=$'\033[90m'
echo
echo "${G}            ▄▄▄▄▄          ■${R}"
echo "${D}        ▄▄▄▄▄▄▄▄▄▄▄▄▄▄${R}"
echo "${G}      ▀▀▀▀▀▀▀▀▀▀▀▀▀▀▀▀▀▀${R}"
echo "${D}    ▄▄▄▄▄▄▄▄▄▄▄▄▄▄▄▄▄▄▄▄▄${R}"
echo "${G}    ▀▀▀▀▀▀▀▀▀▀▀▀▀▀▀▀▀▀▀▀▀${R}"
echo "${D}      ▀▀▀▀▀▀▀▀▀▀▀▀▀▀▀▀▀${R}"
echo
echo "${W}    W O L K E N W E R K${R}"
echo "${GR}    Deine NAS im Finder${R}"
echo
schritt() { echo "${G}  > $1${R}"; }
fehler() { echo; echo "  ✖ $1"; echo; exit 1; }

# --- Xcode -------------------------------------------------------------------
if ! xcodebuild -version >/dev/null 2>&1; then
  fehler "Xcode fehlt. Bitte Xcode aus dem App Store installieren, einmal öffnen und dann diesen Befehl erneut ausführen."
fi

# --- Entwickler-Zertifikat (für die Finder-Erweiterung nötig) ----------------
TEAM=$(security find-certificate -a -c "Apple Development" -p 2>/dev/null \
  | openssl x509 -noout -subject 2>/dev/null \
  | sed -n 's/.*OU *= *\([A-Z0-9]\{10\}\).*/\1/p' | head -1 || true)
if [ -z "$TEAM" ]; then
  fehler "Kein Apple-Entwicklerzertifikat gefunden. In Xcode: Einstellungen → Accounts → mit deiner Apple-ID anmelden → Team auswählen → „Manage Certificates …“ → + → „Apple Development“. Danach diesen Befehl erneut ausführen."
fi
schritt "Entwickler-Team: $TEAM"

# --- Quellcode und XcodeGen holen ----------------------------------------------
BAU="$(mktemp -d /tmp/wolkenwerk-bau.XXXX)"
trap 'rm -rf "$BAU"' EXIT
schritt "Lade den neuesten Stand von GitHub …"
curl -fsSL https://github.com/MitKIprogrammieren/wolkenwerk/archive/refs/heads/main.zip -o "$BAU/quelle.zip"
unzip -q "$BAU/quelle.zip" -d "$BAU"
if command -v xcodegen >/dev/null 2>&1; then
  XG=xcodegen
else
  schritt "Lade XcodeGen …"
  curl -fsSL https://github.com/yonaskolb/XcodeGen/releases/latest/download/xcodegen.zip -o "$BAU/xcodegen.zip"
  unzip -q "$BAU/xcodegen.zip" -d "$BAU"
  XG="$BAU/xcodegen/bin/xcodegen"
fi

# --- Bauen -------------------------------------------------------------------------
cd "$BAU"/wolkenwerk-main/mac
TEAM="$TEAM" "$XG" generate --spec project.yml --quiet
schritt "Baue Wolkenwerk (das dauert beim ersten Mal ein paar Minuten) …"
if ! xcodebuild -project Wolkenwerk.xcodeproj -scheme Wolkenwerk -configuration Release \
      -derivedDataPath "$BAU/build" -allowProvisioningUpdates DEVELOPMENT_TEAM="$TEAM" \
      build > "$BAU/bau.log" 2>&1; then
  grep -E "error:|warning: .*provision|Signing" "$BAU/bau.log" | head -30 || tail -40 "$BAU/bau.log"
  cp "$BAU/bau.log" "$HOME/Desktop/wolkenwerk-bau.log" 2>/dev/null || true
  fehler "Bauen fehlgeschlagen – bitte die Meldungen oben (oder wolkenwerk-bau.log auf dem Schreibtisch) an Claude schicken."
fi

# --- Installieren ------------------------------------------------------------------
schritt "Installiere nach /Applications …"
pkill -x Wolkenwerk 2>/dev/null || true
sleep 1
rm -rf /Applications/Wolkenwerk.app
cp -R "$BAU/build/Build/Products/Release/Wolkenwerk.app" /Applications/
schritt "Starte Wolkenwerk …"
open /Applications/Wolkenwerk.app

echo
echo "${W}  Fertig! Die Wolke sitzt oben in der Menüleiste.${R}"
echo "${GR}  Im Finder erscheint links unter „Orte“ der Eintrag „Wolkenwerk“."
echo "  Falls nicht: Systemeinstellungen → Allgemein → Anmeldeobjekte & Erweiterungen"
echo "  → Dateianbieter → Wolkenwerk einschalten.${R}"
echo
