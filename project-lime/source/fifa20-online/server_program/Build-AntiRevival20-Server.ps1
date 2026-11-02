# Builds fifa20-online\AntiRevival20-Server.exe: the FIFA 20 server as one program (FIFA 21: AntiRevival21-UltimateTeam-Server.exe).
# Needs the build environment ..\..\..\_build-tools\pyinstaller-venv (PyInstaller + the runtime's own third-party
# packages: cryptography 46.0.7, pillow 12.3.0, cffi 2.1.1, pycparser 3.0). Run before Publish-AntiRevival-Launcher.ps1.
param([string]$Output = (Join-Path $PSScriptRoot '..'))
$ErrorActionPreference = 'Stop'
$f20 = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$tools = Join-Path (Resolve-Path (Join-Path $f20 '..\..')).Path '_build-tools'
$python = Join-Path $tools 'pyinstaller-venv\Scripts\python.exe'
if (-not (Test-Path $python)) { throw "Build environment missing: $python (python -m venv; pip install pyinstaller and the runtime's packages)" }
$work = Join-Path $tools 'pyi-work'
$stage = Join-Path $tools 'pyi-stage'
# The packed tree is the source tree without caches, logs or this build folder, and - as Publish-AntiRevival-Launcher.ps1
# requires - no certificates, keys or moduli except the original Online Client files every release ships.
if (Test-Path $stage) { [IO.Directory]::Delete($stage, $true) }
$tree = Join-Path $stage 'fifa20-online'
robocopy $f20 $tree /E /XD __pycache__ server_program logs certs tests /XF *.pyc *.pem *.key *.pfx *.p12 *.env *modulus*.bin AntiRevival20-Server.exe /NFL /NDL /NJH /NJS | Out-Null
foreach ($original in 'runtime-source\gos2015-original-modulus.bin', 'runtime-source\local-gos2015-modulus.bin',
                      'runtime-source\certs\spring18-cert.pem', 'runtime-source\certs\spring18-key.pem') {
    New-Item -ItemType Directory -Force -Path (Split-Path (Join-Path $tree $original)) | Out-Null
    Copy-Item -LiteralPath (Join-Path $f20 $original) -Destination (Join-Path $tree $original)
}
$leaked = Get-ChildItem $tree -Recurse -File | Where-Object { ($_.Extension -in '.pem', '.key', '.pfx', '.p12') -and $_.Name -notlike 'spring18-*' }
if ($leaked) { throw "Refusing to pack key material: $($leaked.FullName -join ', ')" }
$hidden = @((Get-ChildItem "$tree\localfut20" -Filter *.py).BaseName) + @((Get-ChildItem "$tree\runtime-source" -Filter *.py).BaseName) +
          @('anti_revival_fifa20', 'anti_revival_relay', 'antirevival20', 'antirevival20.storage', 'antirevival20.data',
            'antirevival20.data.pg', 'antirevival20.data.local_postgres', 'antirevival20.data.migration',
            'cryptography', 'cryptography.hazmat.primitives.asymmetric.ec', 'PIL', 'PIL.Image')
$arguments = @('-m', 'PyInstaller', '--noconfirm', '--onefile', '--console', '--name', 'AntiRevival20-Server',
               '--distpath', $Output, '--workpath', $work, '--specpath', $work,
               '--paths', $tree, '--paths', "$tree\localfut20", '--paths', "$tree\runtime-source",
               '--add-data', "$tree;fifa20-online", '--exclude-module', 'tkinter')
foreach ($name in ($hidden | Sort-Object -Unique)) { $arguments += @('--hidden-import', $name) }
$arguments += Join-Path $PSScriptRoot 'antirevival20_server.py'
& $python @arguments
if ($LASTEXITCODE -ne 0) { throw "PyInstaller failed ($LASTEXITCODE)" }
Get-Item (Join-Path $Output 'AntiRevival20-Server.exe')
