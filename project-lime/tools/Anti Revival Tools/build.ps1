# Builds "Anti Revival Tools.exe" (WPF, the launcher's look; single file, no console) into the project's root folder, where
# it finds the project (the card engine is backend/*.py, run with Python 3.14).
#   powershell -ExecutionPolicy Bypass -File "tools\Anti Revival Tools\build.ps1"
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$env:PATH = "$env:USERPROFILE\.dotnet10;$env:PATH"; $env:DOTNET_ROOT = "$env:USERPROFILE\.dotnet10"
$out = Join-Path $env:TEMP ('ar-tools-build-' + [guid]::NewGuid().ToString('N'))
dotnet publish (Join-Path $PSScriptRoot 'app\AntiRevival.Tools.csproj') -c Release -o $out --nologo -v q
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)." }
Copy-Item (Join-Path $out 'Anti Revival Tools.exe') (Join-Path $root 'Anti Revival Tools.exe') -Force
Remove-Item -LiteralPath $out -Recurse -Force
Write-Host "Built: $(Join-Path $root 'Anti Revival Tools.exe')"
