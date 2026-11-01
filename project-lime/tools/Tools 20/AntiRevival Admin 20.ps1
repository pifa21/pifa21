# AntiRevival Admin 20 (owner only, 2026-10-19): the FIFA 20 Admin Panel on this PC.
# - FIFA 20 host running on this PC: opens its panel (it runs with the host).
# - Not hosting: starts the panel on its own, on this PC's FIFA 20 host data, until you close this window
#   (it stops by itself if you start hosting, so two programs never write the same clubs).
$ErrorActionPreference = 'Stop'
$port = 18460
$url = "http://127.0.0.1:$port/"
function Answers { try { (Invoke-WebRequest "$($url)api/health" -TimeoutSec 2 -UseBasicParsing).StatusCode -eq 200 } catch { $false } }

if (Answers) {
    Write-Host "The FIFA 20 Admin Panel is running: $url (sign in as kevin)" -ForegroundColor Cyan
    Start-Process $url
    exit 0
}

# The launcher's current runtime: its Python and the FIFA 20 tools.
$components = Join-Path $env:LOCALAPPDATA 'AntiRevival\LocalFUT\components'
$runtime = $null
try {
    $active = (Get-Content -LiteralPath (Join-Path $components 'active.json') -Raw | ConvertFrom-Json).directory
    if ($active -and (Test-Path -LiteralPath (Join-Path $components "$active\fifa20-online\anti_revival_fifa20.py"))) { $runtime = Join-Path $components $active }
} catch { }
if (-not $runtime) {
    $runtime = Get-ChildItem -LiteralPath $components -Directory -ErrorAction SilentlyContinue |
        Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'fifa20-online\anti_revival_fifa20.py') } |
        Sort-Object LastWriteTime | Select-Object -Last 1 -ExpandProperty FullName
}
if (-not $runtime) { Write-Host 'No AntiRevival runtime found. Open the AntiRevival Launcher once, then try again.' -ForegroundColor Red; Read-Host 'Press Enter to close'; exit 2 }
$python = Join-Path $runtime 'python\python.exe'
$tool = Join-Path $runtime 'fifa20-online\anti_revival_fifa20.py'
$home20 = Join-Path $env:LOCALAPPDATA 'AntiRevival\FIFA20Online\host'

Write-Host "Starting the FIFA 20 Admin Panel on this PC's FIFA 20 data. Close this window to stop it." -ForegroundColor Cyan
$env:REFUT_ADMIN_PORT = "$port"
# The FIFA 20 server program (3.0.20+) when the runtime has it, else its Python helper.
$program = Join-Path $runtime 'fifa20-online\AntiRevival20-Server.exe'
$panel = if (Test-Path -LiteralPath $program) { Start-Process -FilePath $program -ArgumentList 'admin-serve', '--home', "`"$home20`"" -NoNewWindow -PassThru }
         else { Start-Process -FilePath $python -ArgumentList "`"$tool`"", 'admin-serve', '--home', "`"$home20`"" -NoNewWindow -PassThru }
for ($i = 0; $i -lt 60 -and -not $panel.HasExited; $i++) { if (Answers) { Start-Process $url; break }; Start-Sleep 1 }
$panel.WaitForExit()
if ($panel.ExitCode -ne 0) { Read-Host 'Press Enter to close' }
