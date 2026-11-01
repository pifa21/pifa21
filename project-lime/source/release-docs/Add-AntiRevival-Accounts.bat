@echo off
setlocal
title Anti Revival - Add Account Names
rem Add one account name to both local game settings so it appears in each launcher's account picker.
rem This changes local launcher lists only; it does not register accounts on a host.

powershell -NoProfile -ExecutionPolicy Bypass -Command "$f='%~f0'; $s=[IO.File]::ReadAllText($f); $i=$s.IndexOf('#PS'+'-START'); if($i -lt 0){Write-Error 'Script body was not found.'; exit 2}; Invoke-Expression $s.Substring($i)"
echo.
if not "%AR_ACCOUNTS_TEST%"=="1" pause
exit /b

#PS-START
$ErrorActionPreference = 'Stop'
$testMode = $env:AR_ACCOUNTS_TEST -eq '1'
if ($PSVersionTable.PSVersion.Major -lt 6) {
  Add-Type -AssemblyName System.Web.Extensions
  $script:jsonSerializer = New-Object System.Web.Script.Serialization.JavaScriptSerializer
  $script:jsonSerializer.MaxJsonLength = 10485760
  $script:jsonSerializer.RecursionLimit = 100
}

function Read-Settings([string]$text) {
  if ($PSVersionTable.PSVersion.Major -ge 6) { return (ConvertFrom-Json -AsHashtable -InputObject $text -ErrorAction Stop) }
  return $script:jsonSerializer.DeserializeObject($text)
}

function Write-Settings($settings) {
  if ($PSVersionTable.PSVersion.Major -ge 6) { return (ConvertTo-Json -InputObject $settings -Depth 100) }
  return $script:jsonSerializer.Serialize($settings)
}

if ($testMode) {
  if (-not $env:AR_ACCOUNTS_ROOT) {
    Write-Host 'TEST MODE requires AR_ACCOUNTS_ROOT. No settings were changed.' -ForegroundColor Red
    exit 2
  }
  $root = [IO.Path]::GetFullPath($env:AR_ACCOUNTS_ROOT)
  $logDir = if ($env:AR_ACCOUNTS_LOGDIR) { $env:AR_ACCOUNTS_LOGDIR } else { Join-Path $root 'test-logs' }
} else {
  $root = Join-Path $env:LOCALAPPDATA 'AntiRevival'
  $logDir = [Environment]::GetFolderPath([Environment+SpecialFolder]::DesktopDirectory)
  if (-not $logDir) { $logDir = $env:USERPROFILE }
}

$script:errors = 0
$script:retiredAccounts = @('HeftyBoy', 'asouljasdream', 'asouljadream')
$log = Join-Path $logDir ('AntiRevival-accounts-{0:yyyyMMdd-HHmmss}.log' -f (Get-Date))
function Say([string]$level, [string]$message) {
  $line = '[{0:HH:mm:ss}] {1,-5} {2}' -f (Get-Date), $level, $message
  $color = switch ($level) { 'OK' { 'Green' } 'ADD' { 'Cyan' } 'WARN' { 'Yellow' } 'ERROR' { 'Red' } default { 'Gray' } }
  Write-Host $line -ForegroundColor $color
  try { Add-Content -LiteralPath $log -Value $line -Encoding UTF8 } catch { Write-Host ('Could not write the log: ' + $_.Exception.Message) -ForegroundColor Yellow }
  if ($level -eq 'ERROR') { $script:errors++ }
}

if ($testMode) {
  $accountName = if ($env:AR_ACCOUNTS_NAME) { $env:AR_ACCOUNTS_NAME.Trim() } else { '' }
} else {
  $accountName = (Read-Host 'Type the account name to add to FIFA 20 and FIFA 21').Trim()
}

$validName = $accountName -match '^[A-Za-z0-9_.-]{3,16}$'
$isRetiredName = $false
foreach ($retired in $script:retiredAccounts) {
  if ([string]::Equals($accountName, $retired, [StringComparison]::OrdinalIgnoreCase)) { $isRetiredName = $true }
}
if (-not $validName) {
  Say 'ERROR' 'Account names must be 3-16 letters, digits, underscores, dots, or hyphens. No settings were changed.'
} elseif ($isRetiredName) {
  Say 'ERROR' 'That account name has been retired and cannot be added. No settings were changed.'
}

function Update-Accounts([string]$game, [string]$requestedName) {
  $path = Join-Path (Join-Path $root $game) 'settings.json'
  Say 'INFO' ("Checking $game settings: $path")

  $settings = $null
  $existed = Test-Path -LiteralPath $path -PathType Leaf
  if ($existed) {
    try {
      $settings = Read-Settings ([IO.File]::ReadAllText($path))
      if ($settings -isnot [System.Collections.IDictionary]) { throw 'The settings JSON root is not an object.' }
    } catch {
      Say 'ERROR' ("Could not safely read settings; left unchanged: " + $_.Exception.Message)
      return
    }
  } else {
    if ($PSVersionTable.PSVersion.Major -ge 6) { $settings = [ordered]@{} }
    else { $settings = New-Object 'System.Collections.Generic.Dictionary[string,object]' }
    Say 'WARN' 'Settings file is missing; a minimal launcher settings file will be created.'
  }

  $hasAccounts = if ($PSVersionTable.PSVersion.Major -ge 6) { $settings.Contains('accounts') } else { $settings.ContainsKey('accounts') }
  if ($hasAccounts) {
    $accountsValue = $settings['accounts']
    if ($accountsValue -isnot [array]) {
      Say 'ERROR' "The 'accounts' setting is not an array; left unchanged."
      return
    }
  } else {
    $accountsValue = @()
  }

  $changed = -not $existed -or -not $hasAccounts
  $removedRetired = 0
  $removedDuplicates = 0
  $retained = [System.Collections.Generic.List[object]]::new()
  $seen = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
  foreach ($entry in $accountsValue) {
    if ($entry -is [string]) {
      $retiredMatch = $false
      foreach ($retired in $script:retiredAccounts) {
        if ([string]::Equals($entry, $retired, [StringComparison]::OrdinalIgnoreCase)) { $retiredMatch = $true; break }
      }
      if ($retiredMatch) { $removedRetired++; $changed = $true; continue }
      if (-not $seen.Add($entry)) { $removedDuplicates++; $changed = $true; continue }
    }
    $retained.Add($entry)
  }

  $alreadyPresent = $false
  foreach ($entry in $retained) {
    if ($entry -is [string] -and [string]::Equals($entry, $requestedName, [StringComparison]::OrdinalIgnoreCase)) {
      $alreadyPresent = $true
      break
    }
  }
  if (-not $alreadyPresent) { $retained.Add($requestedName); $changed = $true }

  foreach ($key in @('hostAccount', 'guestAccount')) {
    $hasSelection = if ($PSVersionTable.PSVersion.Major -ge 6) { $settings.Contains($key) } else { $settings.ContainsKey($key) }
    if ($hasSelection -and $settings[$key] -is [string]) {
      foreach ($retired in $script:retiredAccounts) {
        if ([string]::Equals($settings[$key], $retired, [StringComparison]::OrdinalIgnoreCase)) {
          $settings[$key] = if ($key -eq 'hostAccount') { 'kevin' } else { 'regeed' }
          $changed = $true
          break
        }
      }
    }
  }

  if (-not $changed) {
    Say 'OK' ("'$requestedName' is already saved in $game; no backup or rewrite was needed.")
    return
  }

  $temporary = $path + '.tmp-' + [guid]::NewGuid().ToString('N')
  try {
    $parent = Split-Path -Parent $path
    New-Item -ItemType Directory -Path $parent -Force | Out-Null
    $settings['accounts'] = $retained.ToArray()
    $json = Write-Settings $settings
    [IO.File]::WriteAllText($temporary, $json, [Text.UTF8Encoding]::new($false))

    # Validate the complete temporary file before preserving or replacing anything.
    $check = Read-Settings ([IO.File]::ReadAllText($temporary))
    $checkHasAccounts = if ($check -is [System.Collections.IDictionary]) {
      if ($PSVersionTable.PSVersion.Major -ge 6) { $check.Contains('accounts') } else { $check.ContainsKey('accounts') }
    } else { $false }
    if ($check -isnot [System.Collections.IDictionary] -or -not $checkHasAccounts -or $check['accounts'] -isnot [array]) {
      throw 'The generated settings file did not pass JSON validation.'
    }
    if (-not @($check['accounts'] | Where-Object { $_ -is [string] -and [string]::Equals($_, $requestedName, [StringComparison]::OrdinalIgnoreCase) }).Count) {
      throw 'The generated settings file did not contain the requested account.'
    }
    foreach ($entry in $check['accounts']) {
      foreach ($retired in $script:retiredAccounts) {
        if ($entry -is [string] -and [string]::Equals($entry, $retired, [StringComparison]::OrdinalIgnoreCase)) {
          throw 'The generated settings file still contains a retired account.'
        }
      }
    }

    if ($existed) {
      $backup = $path + '.bak-accounts-' + (Get-Date -Format 'yyyyMMdd-HHmmss-fff') + '-' + [guid]::NewGuid().ToString('N').Substring(0, 8)
      Copy-Item -LiteralPath $path -Destination $backup
      if (-not (Test-Path -LiteralPath $backup -PathType Leaf)) { throw 'The settings backup could not be verified.' }
      Say 'OK' ("Backup saved: $backup")
      Move-Item -LiteralPath $temporary -Destination $path -Force
    } else {
      [IO.File]::Move($temporary, $path)
    }

    if (-not $alreadyPresent) { Say 'ADD' ("Added '$requestedName' to $game.") }
    else { Say 'OK' ("Kept existing '$requestedName' in $game.") }
    if ($removedRetired -gt 0) { Say 'OK' ("Removed $removedRetired retired name(s) from $game.") }
    if ($removedDuplicates -gt 0) { Say 'OK' ("Removed $removedDuplicates duplicate account entry/entries from $game.") }
    Say 'OK' 'Settings saved and validated.'
  } catch {
    Say 'ERROR' ("Could not safely save settings: " + $_.Exception.Message)
  } finally {
    if (Test-Path -LiteralPath $temporary) { Remove-Item -LiteralPath $temporary -Force -ErrorAction SilentlyContinue }
  }
}

try {
  New-Item -ItemType Directory -Path $logDir -Force | Out-Null
  Say 'INFO' ('Log file: ' + $log)
  if ($testMode) { Say 'WARN' ('TEST MODE: settings root is ' + $root) }
  if ($validName -and -not $isRetiredName) {
    Update-Accounts 'FIFA20Online' $accountName
    Update-Accounts 'FIFA21Online' $accountName
  }
} catch {
  Say 'ERROR' ('Stopped: ' + $_.Exception.Message)
}

Write-Host ''
if ($script:errors -eq 0) { Say 'OK' ("Done. '$accountName' is saved in both local game account lists. Select the game and choose it in the launcher.") }
else { Say 'ERROR' ("Finished with $($script:errors) error(s). Read the messages and log above; unsafe settings files were left unchanged.") }
