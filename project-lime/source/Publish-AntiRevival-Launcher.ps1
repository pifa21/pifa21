<#
.SYNOPSIS
  Builds the Anti Revival launcher: one self-contained exe that plays on the Anti Revival VPS. There is no updater:
  players download the new launcher from the GitHub release.
.EXAMPLE
  .\Publish-AntiRevival-Launcher.ps1 -Version 4.0.0 -ReplaceExisting
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Version,
    [switch]$ReplaceExisting,
    [switch]$NoRestore,
    [string]$OutputDirectory = (Join-Path $PSScriptRoot 'SEND TO PLAYERS')
)

$ErrorActionPreference = 'Stop'
# The one launcher is the VPS launcher: its Play button needs the VPS's connection codes (see DEPLOY-VPS.md).
if ((-not $env:VpsFifa21Code -or -not $env:VpsFifa20Code)) {
    throw "Set VpsFifa21Code and VpsFifa20Code (and VpsFifa20QosPort) to the VPS's connection codes before publishing."
}
if ($env:VpsFifa21Code -notmatch '^AR21:[^:]+:[A-Za-z0-9_-]{300,}:[0-9a-f]{48}$' -or $env:VpsFifa20Code -notmatch '^AR20:[^:]+:\d+:') {
    throw 'VpsFifa21Code / VpsFifa20Code are not complete AR21:/AR20: codes (a launcher built with them could not reach the VPS).'
}
$projectRoot = $PSScriptRoot
$launcherDirectory = Join-Path $projectRoot 'launcher'
$projectFile = Join-Path $launcherDirectory 'AntiRevival.Launcher.csproj'
$appProject = Join-Path $launcherDirectory 'app\AntiRevival.Launcher.App.csproj'
$payloadFile = Join-Path $launcherDirectory 'launcher-payload.zip'
$tempRoot = Join-Path ([IO.Path]::GetTempPath()) ('AntiRevival-SingleFile-' + [guid]::NewGuid().ToString('N'))
$payloadRoot = Join-Path $tempRoot 'payload'
$publishRoot = Join-Path $tempRoot 'publish'
# Relative paths are relative to the PowerShell location (not .NET's current directory).
$resolvedOutput = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
$releaseName = 'Anti Revival Launcher.exe'
# Must match RuntimeStore.StubApi in the launcher exe; raise both only when the exe/app-library contract changes.
$stubApi = 1
$backup = $null

$parsedVersion = $null
if (-not [Version]::TryParse($Version, [ref]$parsedVersion) -or $parsedVersion.Build -lt 0) { throw "Version must look like 3.0.1: $Version" }
$Version = $parsedVersion.ToString()
foreach ($required in @('fifa20-online\anti_revival_fifa20.py','fifa20-online\localfut20\server.py','fifa20-online\runtime-source\online_bridge.py','fifa21-online\AntiRevival21-UltimateTeam-Server.exe','fifa21-online\runtime-source\ultimateteam21\players.json')) {
    if (-not (Test-Path -LiteralPath (Join-Path $projectRoot $required) -PathType Leaf)) { throw "Required FIFA 20 Online file is missing: $required" }
}

if (-not (Test-Path -LiteralPath $projectFile -PathType Leaf)) { throw "Launcher project was not found: $projectFile" }
if (Test-Path -LiteralPath $payloadFile) { throw "Refusing to overwrite an existing build payload: $payloadFile" }
if (Test-Path -LiteralPath $resolvedOutput) {
    if (-not $ReplaceExisting) { throw "Output already exists and was left untouched: $resolvedOutput. Use -ReplaceExisting to preserve it as a backup." }
    # Previous releases are kept outside the project so they never mix with source or a new package.
    $backupRoot = Join-Path (Split-Path $projectRoot -Parent) 'AntiRevival-release-backups'
    New-Item -ItemType Directory -Path $backupRoot -Force | Out-Null
    $backup = Join-Path $backupRoot ('release-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
    # Copy, then empty the folder in place: Explorer or a terminal may hold the folder itself open.
    Copy-Item -LiteralPath $resolvedOutput -Destination $backup -Recurse
    Get-ChildItem -LiteralPath $resolvedOutput -Force | Remove-Item -Recurse -Force
    Write-Host "Previous release preserved in $backup"
}


New-Item -ItemType Directory -Path $payloadRoot,$publishRoot -Force | Out-Null
try {
    $files = [System.Collections.Generic.List[IO.FileInfo]]::new()
    # Online-only launcher. Each game ships its original Online Client files unchanged (FIFA 20: the V61.8
    # runtime-source trust patch, focus/CardsDLL guards, CA moduli and its spring18 listener certificate;
    # FIFA 21: the v6 Aurora21 server, which carries trust-patch, and AntiRevival21-LocalAuthBridge.exe).
    # Nothing else that holds key material is packaged; the hosts' own CAs and bridge keys are created on each host.
    $originalClientFiles = @(
        'fifa20-online\runtime-source\PATCH_RUNNING_FIFA20_TRUST.py',
        'fifa20-online\runtime-source\PATCH_RUNNING_FIFA20_FOCUS_GUARD.py',
        'fifa20-online\runtime-source\cardsdll_match_end_guard.py',
        'fifa20-online\runtime-source\PATCH_RUNNING_FIFA20_MATCH_TIME.py',
        'fifa20-online\runtime-source\cardsdll_native_ping_guard.py',
        'fifa20-online\runtime-source\gos2015-original-modulus.bin',
        'fifa20-online\runtime-source\local-gos2015-modulus.bin',
        'fifa20-online\runtime-source\certs\spring18-cert.pem',
        'fifa20-online\runtime-source\certs\spring18-key.pem',
        'fifa21-online\AntiRevival21-LocalAuthBridge.exe',
        'fifa21-online\trust\gos2015-original-modulus.bin'
    )
    foreach ($required in $originalClientFiles) {
        if (-not (Test-Path -LiteralPath (Join-Path $projectRoot $required) -PathType Leaf)) { throw "Required original Online Client file is missing: $required" }
    }
    foreach ($directory in @('python','fifa20-online','fifa21-online')) {
        $source = Join-Path $projectRoot $directory
        if (-not (Test-Path -LiteralPath $source -PathType Container)) { throw "Required payload directory is missing: $directory" }
        foreach ($file in Get-ChildItem -LiteralPath $source -File -Recurse -Force) {
            $relative = $file.FullName.Substring($source.Length).TrimStart('\','/')
            $segments = $relative -split '[\\/]'
            if ($directory -ne 'fifa20-online' -and $segments -contains 'fifa20-online') { continue }
            if ($directory -eq 'fifa20-online' -and $segments -contains 'server_program') { continue }   # build files only
            # Players only join the VPS: the hosts' database and FIFA 20 server program stay out (joining runs the Python helper).
            if ($directory -eq 'fifa21-online' -and $segments[0] -eq 'postgres') { continue }
            if ($directory -eq 'fifa20-online' -and $relative -eq 'AntiRevival20-Server.exe') { continue }
            $isOriginal = $originalClientFiles -contains (Join-Path $directory $relative)
            if ($directory -in @('fifa20-online','fifa21-online') -and ($file.Name -like '*.env' -or $segments -contains 'tests')) {
                throw "Refusing to package a forbidden file: $relative"
            }
            if (-not $isOriginal -and ($segments -contains '__pycache__' -or $segments -contains 'certs' -or $file.Extension -in @('.pyc','.pem','.key','.pfx','.p12') -or
                $file.Name -like '*modulus*.bin')) { continue }
            $destination = Join-Path (Join-Path $payloadRoot $directory) $relative
            New-Item -ItemType Directory -Path (Split-Path $destination -Parent) -Force | Out-Null
            Copy-Item -LiteralPath $file.FullName -Destination $destination
            $files.Add((Get-Item -LiteralPath $destination))
        }
    }

    # The launcher's app library (main window, theme, managers): the launcher exe loads it from the runtime.
    $appOut = Join-Path $tempRoot 'app'
    $appArguments = @('build',$appProject,'-c','Release','--output',$appOut,'--nologo','-p:DebugType=None','-p:DebugSymbols=false')
    if ($NoRestore) { $appArguments += '--no-restore' }
    & dotnet @appArguments
    if ($LASTEXITCODE -ne 0) { throw "Launcher app library build failed with exit code $LASTEXITCODE." }
    $appDll = Join-Path $payloadRoot 'launcher\AntiRevival.Launcher.App.dll'
    New-Item -ItemType Directory -Path (Split-Path $appDll -Parent) -Force | Out-Null
    Copy-Item -LiteralPath (Join-Path $appOut 'AntiRevival.Launcher.App.dll') -Destination $appDll
    $files.Add((Get-Item -LiteralPath $appDll))
    $versionFile = Join-Path $payloadRoot 'version.json'
    [IO.File]::WriteAllText($versionFile, ([ordered]@{ version = $Version; stubApi = $stubApi } | ConvertTo-Json -Compress), [Text.UTF8Encoding]::new($false))
    $files.Add((Get-Item -LiteralPath $versionFile))

    $manifest = @($files | ForEach-Object {
        [ordered]@{ Path=$_.FullName.Substring($payloadRoot.Length).TrimStart('\').Replace('\','/'); Length=$_.Length; Sha256=(Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash }
    })
    $manifestPath = Join-Path $payloadRoot 'payload-manifest.json'
    ConvertTo-Json -InputObject $manifest -Depth 4 | Set-Content -LiteralPath $manifestPath -Encoding UTF8

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::CreateFromDirectory($payloadRoot, $payloadFile, [IO.Compression.CompressionLevel]::Optimal, $false)
    $payloadSize = (Get-Item -LiteralPath $payloadFile).Length
    if ($payloadSize -lt 1000000) { throw 'Embedded payload archive is unexpectedly small.' }

    $exe = $null
    if ($true) {
        $arguments = @('publish',$projectFile,'-c','Release','-r','win-x64','--self-contained','true',
            '-p:PublishSingleFile=true','-p:IncludeNativeLibrariesForSelfExtract=true','-p:EnableCompressionInSingleFile=true',
            '-p:DebugType=None','-p:DebugSymbols=false',"-p:Version=$Version",'--output',$publishRoot,'--nologo')
        if ($NoRestore) { $arguments += '--no-restore' }
        & dotnet @arguments
        if ($LASTEXITCODE -ne 0) { throw "Launcher publish failed with exit code $LASTEXITCODE." }
        $exe = Join-Path $publishRoot 'AntiRevival-Launcher.exe'
        if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) { throw 'The self-contained launcher executable was not produced.' }
    }

    New-Item -ItemType Directory -Path $resolvedOutput -Force | Out-Null
    $expected = @()
    if ($true) {
        Copy-Item -LiteralPath $exe -Destination (Join-Path $resolvedOutput $releaseName)
        $expected = @($releaseName)
        # The player guide ships with every full release.
        $readme = Join-Path $projectRoot 'release-docs\README.md'
        if (-not (Test-Path -LiteralPath $readme -PathType Leaf)) { throw "The player guide is missing: $readme" }
        Copy-Item -LiteralPath $readme -Destination (Join-Path $resolvedOutput 'README.md'); $expected += 'README.md'
        $adminGuide = Join-Path $projectRoot 'release-docs\ADMIN_PANEL_GUIDE.md'
        if (Test-Path -LiteralPath $adminGuide -PathType Leaf) { Copy-Item -LiteralPath $adminGuide -Destination (Join-Path $resolvedOutput 'ADMIN_PANEL_GUIDE.md'); $expected += 'ADMIN_PANEL_GUIDE.md' }
    }
    $contents = @(Get-ChildItem -LiteralPath $resolvedOutput -Force | ForEach-Object Name | Sort-Object)
    if (($contents -join '|') -ne (($expected | Sort-Object) -join '|')) { throw 'The output folder is not a clean release.' }

    Write-Host "Release $Version" -ForegroundColor Green
    Write-Host "Launcher: $resolvedOutput\$releaseName"
    Write-Host "Embedded runtime payload: $($files.Count) files, $([math]::Round($payloadSize / 1MB,1)) MB compressed."
} catch {
    if (Test-Path -LiteralPath $resolvedOutput) { Get-ChildItem -LiteralPath $resolvedOutput -Force | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue }
    if ($backup -and (Test-Path -LiteralPath $backup)) {
        Get-ChildItem -LiteralPath $backup -Force | Copy-Item -Destination $resolvedOutput -Recurse -Force
        Write-Host "Publish failed; the previous release was restored to $resolvedOutput" -ForegroundColor Yellow
    }
    throw
} finally {
    if (Test-Path -LiteralPath $payloadFile) { Remove-Item -LiteralPath $payloadFile -Force }
    if (Test-Path -LiteralPath $tempRoot) { Remove-Item -LiteralPath $tempRoot -Recurse -Force }
}
