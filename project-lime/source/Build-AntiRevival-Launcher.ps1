[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$projectRoot = $PSScriptRoot
$projectFile = Join-Path $projectRoot 'launcher\AntiRevival.Launcher.csproj'
$outputFile = Join-Path $projectRoot 'launcher\bin\Release\net8.0-windows\win-x64\AntiRevival-Launcher.exe'

if (-not (Test-Path -LiteralPath $projectFile -PathType Leaf)) {
    throw "Launcher project was not found: $projectFile"
}

& dotnet build $projectFile -c Release --nologo
if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $outputFile -PathType Leaf)) {
    throw "Launcher build failed with exit code $LASTEXITCODE."
}

Write-Host "Built: $outputFile" -ForegroundColor Green
Write-Host "For a portable self-contained release, run Publish-AntiRevival-Launcher.ps1." -ForegroundColor Cyan
