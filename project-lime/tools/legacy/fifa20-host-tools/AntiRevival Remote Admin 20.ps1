# AntiRevival Remote Admin 20 (owner only, 2026-10-19): the FIFA 20 Admin Panel of another player's host, from this PC.
# Every change is signed with the owner key and saved in that host's own database (the one the player plays on).
# The host must be hosting FIFA 20 (Host & Play) with AntiRevival 3.0.6 or newer. Needs the owner key
# (%LOCALAPPDATA%\AntiRevival\owner-admin\owner-admin-key.pem), which exists only on this PC.
$ErrorActionPreference = 'Stop'
$ownerDir = Join-Path $env:LOCALAPPDATA 'AntiRevival\owner-admin'
$key = Join-Path $ownerDir 'owner-admin-key.pem'
if (-not (Test-Path -LiteralPath $key)) { Write-Host "The owner key is missing: $key" -ForegroundColor Red; Read-Host 'Press Enter to close'; exit 2 }

$components = Join-Path $env:LOCALAPPDATA 'AntiRevival\LocalFUT\components'
$runtime = $null
try {
    $active = (Get-Content -LiteralPath (Join-Path $components 'active.json') -Raw | ConvertFrom-Json).directory
    if ($active -and (Test-Path -LiteralPath (Join-Path $components "$active\fifa20-online\localfut20\remote_panel.py"))) { $runtime = Join-Path $components $active }
} catch { }
if (-not $runtime) {
    $runtime = Get-ChildItem -LiteralPath $components -Directory -ErrorAction SilentlyContinue |
        Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'fifa20-online\localfut20\remote_panel.py') } |
        Sort-Object LastWriteTime | Select-Object -Last 1 -ExpandProperty FullName
}
if (-not $runtime) { Write-Host 'AntiRevival 3.0.6 or newer is needed on this PC. Run its updater, then try again.' -ForegroundColor Red; Read-Host 'Press Enter to close'; exit 2 }
$python = Join-Path $runtime 'python\python.exe'
$tool = Join-Path $runtime 'fifa20-online\anti_revival_fifa20.py'

# The host's address: the IP players join (its join code shows it). The last one is remembered.
$lastFile = Join-Path $ownerDir 'last-host-20.txt'
$last = if (Test-Path -LiteralPath $lastFile) { (Get-Content -LiteralPath $lastFile -Raw).Trim() } else { '' }
$prompt = if ($last) { "FIFA 20 host address (Enter = $last)" } else { 'FIFA 20 host address (the IP players join)' }
$hostAddress = (Read-Host $prompt).Trim()
if (-not $hostAddress) { $hostAddress = $last }
if ($hostAddress -notmatch '^[A-Za-z0-9.\-]+$') { Write-Host "Not an address: $hostAddress" -ForegroundColor Red; Read-Host 'Press Enter to close'; exit 2 }
Set-Content -LiteralPath $lastFile -Value $hostAddress

Write-Host "Opening the FIFA 20 Admin Panel of $hostAddress (sign in as kevin). Close this window to stop." -ForegroundColor Cyan
# The FIFA 20 server program (3.0.20+) when the runtime has it, else its Python helper.
$program = Join-Path $runtime 'fifa20-online\AntiRevival20-Server.exe'
$panel = if (Test-Path -LiteralPath $program) { Start-Process -FilePath $program -ArgumentList 'remote-panel', '--host', $hostAddress, '--key', "`"$key`"" -NoNewWindow -PassThru }
         else { Start-Process -FilePath $python -ArgumentList "`"$tool`"", 'remote-panel', '--host', $hostAddress, '--key', "`"$key`"" -NoNewWindow -PassThru }
for ($i = 0; $i -lt 30 -and -not $panel.HasExited; $i++) {
    try { if ((Invoke-WebRequest 'http://127.0.0.1:18462/api/health' -TimeoutSec 2 -UseBasicParsing).StatusCode -eq 200) { Start-Process 'http://127.0.0.1:18462/'; break } } catch { }
    Start-Sleep 1
}
$panel.WaitForExit()
if ($panel.ExitCode -ne 0) { Read-Host 'Press Enter to close' }
