# Builds the data miner against the Frostbite Modding Tool checkout and runs it (Anti Revival Tools: FIFA 21 > Game tools).
# Read-only on the game: it extracts FIFA 21's databases into the output folder.
param([Parameter(Mandatory = $true)][string]$FmtRoot, [string]$GameRoot, [string]$InputDir, [Parameter(Mandatory = $true)][string]$Output)
$ErrorActionPreference = 'Stop'
$env:DOTNET_ROLL_FORWARD = 'Major'   # built for .NET 7/8; a newer runtime runs it when that one is missing
dotnet build (Join-Path $PSScriptRoot 'Fifa21DataMiner.csproj') -c Debug --nologo -v q "-p:FmtRoot=$FmtRoot"
if ($LASTEXITCODE -ne 0) { throw "Build failed ($LASTEXITCODE)." }
# --input: databases already extracted (FMT does not yet expose FIFA 21's ChunkFileCollector payloads; see README.md).
$source = if ($InputDir) { @('--input', $InputDir) } else { @('--game', $GameRoot) }
dotnet (Join-Path $FmtRoot 'FrostbiteModdingUI\bin\Debug\net7.0-windows\Fifa21DataMiner.dll') @source --output $Output
if ($LASTEXITCODE -ne 0) { throw "The data miner failed ($LASTEXITCODE)." }
