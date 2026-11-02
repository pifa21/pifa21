# Anti Revival Remote Admin (owner only, 2026-10-18).
# Opens the Admin Panel on this PC for the accounts on another player's host: every change is saved in that host's
# database, the one the player actually plays on. The host must be hosting (Host & Play) with the latest 3.0.3.
# Needs the owner key (%LOCALAPPDATA%\AntiRevival\owner-admin\owner-admin-key.pem), which exists only on this PC.
$ErrorActionPreference = 'Stop'
$ownerDir = Join-Path $env:LOCALAPPDATA 'AntiRevival\owner-admin'
$key = Join-Path $ownerDir 'owner-admin-key.pem'
if (-not (Test-Path -LiteralPath $key)) { Write-Host "The owner key is missing: $key" -ForegroundColor Red; Read-Host 'Press Enter to close'; exit 2 }

# The server program next to this file (it has remote-panel whatever this PC's launcher has installed);
# otherwise the launcher's current runtime.
$components = Join-Path $env:LOCALAPPDATA 'AntiRevival\LocalFUT\components'
$server = $null
$bundled = Join-Path $PSScriptRoot 'AntiRevival21-UltimateTeam-Server.exe'
if (Test-Path -LiteralPath $bundled) { $server = $bundled }
if (-not $server) { try {
    $active = (Get-Content -LiteralPath (Join-Path $components 'active.json') -Raw | ConvertFrom-Json).directory
    $candidate = Join-Path $components "$active\fifa21-online\AntiRevival21-UltimateTeam-Server.exe"
    if ($active -and (Test-Path -LiteralPath $candidate)) { $server = $candidate }
} catch { } }
if (-not $server) {
    $server = Get-ChildItem -LiteralPath $components -Directory -ErrorAction SilentlyContinue |
        ForEach-Object { Join-Path $_.FullName 'fifa21-online\AntiRevival21-UltimateTeam-Server.exe' } |
        Where-Object { Test-Path -LiteralPath $_ } | Sort-Object { (Get-Item -LiteralPath $_).LastWriteTime } | Select-Object -Last 1
}
if (-not $server) { Write-Host 'No Anti Revival runtime found. Open the Anti Revival Launcher once, then try again.' -ForegroundColor Red; Read-Host 'Press Enter to close'; exit 2 }

# The host's address: the public IP its players join (for example 152.173.117.201). The last one is remembered.
$lastFile = Join-Path $ownerDir 'last-host.txt'
$last = if (Test-Path -LiteralPath $lastFile) { (Get-Content -LiteralPath $lastFile -Raw).Trim() } else { '' }
$prompt = if ($last) { "Host address (Enter = $last)" } else { 'Host address (the IP players join, e.g. 152.173.117.201)' }
$hostAddress = (Read-Host $prompt).Trim()
if (-not $hostAddress) { $hostAddress = $last }
if ($hostAddress -notmatch '^[A-Za-z0-9.\-]+(:\d{1,5})?$') { Write-Host "Not an address: $hostAddress" -ForegroundColor Red; Read-Host 'Press Enter to close'; exit 2 }
Set-Content -LiteralPath $lastFile -Value $hostAddress

Write-Host "Opening the Admin Panel for $hostAddress (sign in as kevin). Close this window to stop." -ForegroundColor Cyan
& $server remote-panel --host $hostAddress --key $key
if ($LASTEXITCODE -ne 0) { Read-Host 'Press Enter to close' }
