@echo off
setlocal
title AntiRevival - Add accounts (FIFA 20 + FIFA 21)
rem Owner tool (never shipped). Type a username, press Enter: it is added to the FIFA 20 server, the FIFA 21 server,
rem this PC's launcher (both games) and the launcher's built-in list for the next release. Empty line = finish.
rem Existing accounts, clubs and coins are never changed; every file is backed up before its first change.

powershell -NoProfile -ExecutionPolicy Bypass -Command "$f='%~f0'; $s=[IO.File]::ReadAllText($f); $i=$s.IndexOf('#PS'+'-START'); Invoke-Expression $s.Substring($i)"
echo.
pause
exit /b

#PS-START
$ErrorActionPreference = 'Stop'
$root = if ($env:AR_OWNER_TEST_ROOT) { $env:AR_OWNER_TEST_ROOT } else { Join-Path $env:LOCALAPPDATA 'AntiRevival' }
$project = if ($env:AR_OWNER_TEST_PROJECT) { $env:AR_OWNER_TEST_PROJECT } else { 'D:\claude fut 20\Project21-LocalFUT\Project21-LocalFUT' }
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$backedUp = @{}
function Backup([string]$file) {
    if ((Test-Path $file) -and -not $backedUp[$file]) { Copy-Item $file "$file.bak-$stamp"; $backedUp[$file] = $true }
}
function Write-Json([string]$file, $value) {
    New-Item -ItemType Directory -Force -Path (Split-Path $file) | Out-Null
    [IO.File]::WriteAllText($file, ($value | ConvertTo-Json -Depth 20), [Text.UTF8Encoding]::new($false))
}

# FIFA 20 server: the host's accounts-add (one account per name, as a first Join & Play would create it).
$home20 = Join-Path $root 'FIFA20Online\host'
$tool20 = Join-Path $project 'fifa20-online\anti_revival_fifa20.py'
$python = (Get-Command python -ErrorAction SilentlyContinue).Source
if (-not $python) {
    $active = Get-Content (Join-Path $root 'LocalFUT\components\active.json') -Raw | ConvertFrom-Json
    $python = Join-Path $root "LocalFUT\components\$($active.directory)\python\python.exe"
}
function Add-Fifa20([string]$name) {
    if (-not (Test-Path (Join-Path $home20 'runtime'))) { return 'skipped (no FIFA 20 host on this PC)' }
    $ErrorActionPreference = 'Continue'   # the server logs to stderr; its answer is the last stdout line
    $out = & $python $tool20 accounts-add --home $home20 --names $name 2>$null | Select-Object -Last 1
    if (-not $out) { return "FAILED: its club database did not answer (see $home20\runtime\postgres\logs\postgres.log)" }
    $result = "$out" | ConvertFrom-Json
    if (-not $result.ok) { return "FAILED: $($result.error)" }
    if ($result.accounts[0].created) { 'added' } else { 'already there' }
}

# FIFA 21 server: state\player-names.json, keyed by the id the server derives from the name (PeerAccounts.IdentityOf).
$names21 = Join-Path $root 'FIFA21Online\host\runtime\state\player-names.json'
function Add-Fifa21([string]$name) {
    $hash = [Security.Cryptography.SHA256]::Create().ComputeHash([Text.Encoding]::UTF8.GetBytes('anti-revival-account:' + $name.ToLowerInvariant()))
    $value = [Numerics.BigInteger]::Zero
    foreach ($b in $hash[0..7]) { $value = $value * 256 + $b }
    $id = '7' + [Numerics.BigInteger]::Remainder($value, [Numerics.BigInteger]::Pow(10, 17)).ToString().PadLeft(17, '0')
    $list = [ordered]@{}
    if (Test-Path $names21) { (Get-Content $names21 -Raw | ConvertFrom-Json).PSObject.Properties | ForEach-Object { $list[$_.Name] = $_.Value } }
    if ($list.Contains($id)) { return 'already there' }
    Backup $names21
    $list[$id] = $name
    Write-Json $names21 $list
    'added'
}

# This PC's launcher: the Host & Play / Join & Play account lists of both games.
function Add-Launcher([string]$name) {
    $added = $false
    foreach ($game in 'FIFA20Online', 'FIFA21Online') {
        $file = Join-Path $root "$game\settings.json"
        $settings = [ordered]@{}
        if (Test-Path $file) { (Get-Content $file -Raw | ConvertFrom-Json).PSObject.Properties | ForEach-Object { $settings[$_.Name] = $_.Value } }
        $accounts = [Collections.Generic.List[string]]::new()
        foreach ($n in @('kevin', 'regeed', 'kxyn') + @($settings['accounts'])) { if ($n -and -not ($accounts | Where-Object { $_ -ieq $n })) { $accounts.Add([string]$n) } }
        if ($accounts | Where-Object { $_ -ieq $name }) { continue }
        Backup $file
        $accounts.Add($name)
        $settings['accounts'] = $accounts.ToArray()
        Write-Json $file $settings
        $added = $true
    }
    if ($added) { 'added (FIFA 20 + FIFA 21)' } else { 'already there' }
}

# The launcher's built-in list (AccountProfiles.Defaults): every launcher built from now on lists the name.
$defaults = Join-Path $project 'launcher\AntiRevival.AccountProfiles.cs'
function Add-Release([string]$name) {
    if (-not (Test-Path $defaults)) { return 'skipped (launcher source not found)' }
    $text = [IO.File]::ReadAllText($defaults)
    $m = [regex]::Match($text, 'Defaults = \[(?<list>[^\]]*)\];')
    if (-not $m.Success) { return 'skipped (built-in list not found)' }
    $current = @([regex]::Matches($m.Groups['list'].Value, '"([^"]+)"') | ForEach-Object { $_.Groups[1].Value })
    if ($current | Where-Object { $_ -ieq $name }) { return 'already there' }
    Backup $defaults
    $list = (@($current) + $name | ForEach-Object { '"' + $_ + '"' }) -join ', '
    [IO.File]::WriteAllText($defaults, $text.Remove($m.Index, $m.Length).Insert($m.Index, "Defaults = [$list];"), [Text.UTF8Encoding]::new($false))
    'added (in the next launcher you build and send)'
}

Write-Host 'Type a username and press Enter to add it everywhere. Press Enter on an empty line to finish.'
Write-Host 'Usernames: 3-16 letters, digits, _ . or - (no spaces).'
$queued = @(if ($env:AR_OWNER_NAMES) { $env:AR_OWNER_NAMES -split ',' }); $next = 0   # tests only
$done = @()
while ($true) {
    Write-Host ''
    $name = if ($env:AR_OWNER_NAMES) { if ($next -lt $queued.Count) { $queued[$next]; $next++ } else { '' } } else { Read-Host 'Username' }
    $name = "$name".Trim()
    if (-not $name) { break }
    if ($name -notmatch '^[A-Za-z0-9_.-]{3,16}$') { Write-Host "  '$name' is not a valid username (3-16 letters, digits, _ . or -). Not added." -ForegroundColor Red; continue }
    foreach ($step in @(@('FIFA 20 server', { Add-Fifa20 $name }), @('FIFA 21 server', { Add-Fifa21 $name }),
                        @('Launcher (this PC)', { Add-Launcher $name }), @('Launcher (next release)', { Add-Release $name }))) {
        try { $r = & $step[1] } catch { $r = "FAILED: $($_.Exception.Message)" }
        Write-Host ("  {0,-24} {1}" -f $step[0], $r) -ForegroundColor $(if ("$r" -like 'FAILED*') { 'Red' } elseif ("$r" -like 'skipped*') { 'Yellow' } else { 'Green' })
    }
    $done += $name
}
Write-Host ''
if ($done.Count) {
    Write-Host ("Finished: " + ($done -join ', ')) -ForegroundColor Green
    Write-Host 'Close and reopen the launcher to see new names. Players get them in the next launcher release (ask Claude to build it).'
} else { Write-Host 'No usernames entered. Nothing changed.' }
