# Wolkenwerk fuer Windows - installieren oder aktualisieren
# Aufruf (PowerShell):
#   irm https://raw.githubusercontent.com/MitKIprogrammieren/wolkenwerk/main/windows/installieren.ps1 | iex

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

function Logo {
    $g = 'Green'; $d = 'DarkGreen'
    Write-Host ''
    Write-Host '            ▄▄▄▄▄          ' -ForegroundColor $g -NoNewline; Write-Host '■' -ForegroundColor $g
    Write-Host '        ▄▄▄▄▄▄▄▄▄▄▄▄▄▄     ' -ForegroundColor $d
    Write-Host '      ▀▀▀▀▀▀▀▀▀▀▀▀▀▀▀▀▀▀   ' -ForegroundColor $g
    Write-Host '    ▄▄▄▄▄▄▄▄▄▄▄▄▄▄▄▄▄▄▄▄▄  ' -ForegroundColor $d
    Write-Host '    ▀▀▀▀▀▀▀▀▀▀▀▀▀▀▀▀▀▀▀▀▀  ' -ForegroundColor $g
    Write-Host '      ▀▀▀▀▀▀▀▀▀▀▀▀▀▀▀▀▀   ' -ForegroundColor $d
    Write-Host ''
    Write-Host '    W O L K E N W E R K' -ForegroundColor White
    Write-Host '    Deine NAS im Explorer' -ForegroundColor DarkGray
    Write-Host ''
}

function Schritt($text) { Write-Host "  > $text" -ForegroundColor Green }

Logo

if ([Environment]::OSVersion.Version.Build -lt 17763) {
    throw 'Wolkenwerk braucht Windows 10 (Version 1809) oder neuer.'
}

# --- .NET SDK ---------------------------------------------------------------
$env:Path = "$env:ProgramFiles\dotnet;$env:Path"
$sdk = $null
try { $sdk = (& dotnet --list-sdks 2>$null) | Where-Object { $_ -match '^(8|9|1\d)\.' } } catch { }
if (-not $sdk) {
    Schritt '.NET 8 SDK wird installiert (einmalig, ein paar Minuten) ...'
    winget install --id Microsoft.DotNet.SDK.8 -e --silent --accept-source-agreements --accept-package-agreements | Out-Null
    $env:Path = "$env:ProgramFiles\dotnet;$env:Path"
}

# --- Quellcode holen --------------------------------------------------------
$bau = Join-Path $env:TEMP 'wolkenwerk-bau'
if (Test-Path $bau) { Remove-Item $bau -Recurse -Force }
New-Item -ItemType Directory $bau | Out-Null
Schritt 'Lade den neuesten Stand von GitHub ...'
Invoke-WebRequest 'https://github.com/MitKIprogrammieren/wolkenwerk/archive/refs/heads/main.zip' -OutFile "$bau\quelle.zip" -UseBasicParsing
Expand-Archive "$bau\quelle.zip" -DestinationPath $bau
$projekt = Get-ChildItem $bau -Recurse -Filter 'Wolkenwerk.csproj' | Select-Object -First 1

# --- Bauen ------------------------------------------------------------------
$ziel = Join-Path $env:LOCALAPPDATA 'Programs\Wolkenwerk'
Get-Process Wolkenwerk -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 500
Schritt 'Baue Wolkenwerk ...'
& dotnet publish $projekt.FullName -c Release -o $ziel --nologo -v quiet
if ($LASTEXITCODE -ne 0) { throw 'Bauen fehlgeschlagen - bitte die Meldungen oben als Bildschirmfoto an Claude schicken.' }

# --- Verknuepfung im Startmenue (mit Logo) -----------------------------------
Schritt 'Lege Startmenue-Eintrag an ...'
$lnk = Join-Path ([Environment]::GetFolderPath('Programs')) 'Wolkenwerk.lnk'
$shell = New-Object -ComObject WScript.Shell
$v = $shell.CreateShortcut($lnk)
$v.TargetPath = Join-Path $ziel 'Wolkenwerk.exe'
$v.WorkingDirectory = $ziel
$v.IconLocation = (Join-Path $ziel 'wolkenwerk.ico') + ',0'
$v.Description = 'Wolkenwerk - deine NAS im Explorer'
$v.Save()

Remove-Item $bau -Recurse -Force -ErrorAction SilentlyContinue

Schritt 'Starte Wolkenwerk ...'
# Ueber den Explorer starten, damit Wolkenwerk als normaler Benutzer laeuft (auch aus einer Admin-PowerShell)
Start-Process explorer.exe -ArgumentList ('"' + (Join-Path $ziel 'Wolkenwerk.exe') + '"')
Write-Host ''
Write-Host '  Fertig! Das Wolken-Symbol sitzt unten rechts in der Taskleiste' -ForegroundColor White
Write-Host '  (evtl. unter dem kleinen Pfeil ^). Links im Explorer erscheint "Wolkenwerk".' -ForegroundColor DarkGray
Write-Host ''
