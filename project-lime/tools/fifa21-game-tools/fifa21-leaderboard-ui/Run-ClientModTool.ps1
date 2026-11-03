# Builds the client mod generator (Top 25 captions, currency text and artwork as one .fbmod) against the Frostbite Modding
# Tool checkout and runs it (Anti Revival Tools: FIFA 21 > Game tools). FIFA must be closed; -Compile copies about 40 GB.
param([Parameter(Mandatory = $true)][string]$FmtRoot, [Parameter(Mandatory = $true)][string]$GameRoot,
      [Parameter(Mandatory = $true)][string]$Profile, [Parameter(Mandatory = $true)][string]$Output, [switch]$Compile)
$ErrorActionPreference = 'Stop'
$env:DOTNET_ROLL_FORWARD = 'Major'   # built for .NET 7/8; a newer runtime runs it when that one is missing
if (Get-Process -Name FIFA21 -ErrorAction SilentlyContinue) { throw 'Close FIFA 21 first.' }
# The patched ZIP library and the reviewed FMT warning fixes come in through ZipDependency.targets (as the original builder does).
dotnet build (Join-Path $PSScriptRoot 'Aurora21.LeaderboardUiTool.csproj') -c Debug --nologo -v q "-p:FmtRoot=$FmtRoot" `
    "-p:CustomAfterMicrosoftCommonTargets=$(Join-Path $PSScriptRoot 'ZipDependency.targets')"
if ($LASTEXITCODE -ne 0) { throw "Build failed ($LASTEXITCODE)." }
$tool = Join-Path $FmtRoot 'FrostbiteModdingUI\bin\Debug\net7.0-windows\Aurora21-LeaderboardUiTool.exe'
$arguments = @($GameRoot, $Profile, $Output) + $(if ($Compile) { '--compile' } else { @() })
& $tool @arguments
if ($LASTEXITCODE -ne 0) { throw "The client mod tool failed ($LASTEXITCODE)." }
