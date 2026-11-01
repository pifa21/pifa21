@echo off
setlocal
title Anti Revival - Network Fix
rem Anti Revival network fix: hosts file, firewall, ports, VPN check. Double-click it; it asks for administrator rights.
rem Everything is shown here and saved to a log file on the Desktop.

if not "%AR_FIX_TEST%"=="1" (
  net session >nul 2>&1
  if errorlevel 1 (
    echo Asking Windows for administrator rights...
    powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
    exit /b
  )
)

powershell -NoProfile -ExecutionPolicy Bypass -Command "$f='%~f0'; $s=[IO.File]::ReadAllText($f); $i=$s.IndexOf('#PS'+'-START'); Invoke-Expression $s.Substring($i)"
echo.
pause
exit /b

#PS-START
$ErrorActionPreference = 'Stop'
$test = $env:AR_FIX_TEST -eq '1'
$hosts = if ($test -and $env:AR_FIX_HOSTS) { $env:AR_FIX_HOSTS } else { Join-Path $env:windir 'System32\drivers\etc\hosts' }
$logDir = if ($test -and $env:AR_FIX_LOGDIR) { $env:AR_FIX_LOGDIR } else { [Environment]::GetFolderPath('Desktop') }
$log = Join-Path $logDir ('AntiRevival-fix-{0:yyyyMMdd-HHmmss}.log' -f (Get-Date))
$script:fails = 0; $script:warns = 0
$colors = @{ OK = 'Green'; FAIL = 'Red'; WARN = 'Yellow'; INFO = 'Gray'; STEP = 'Cyan'; FIX = 'Magenta' }
function Say([string]$level, [string]$text) {
  $line = '[{0:HH:mm:ss}] {1,-4} {2}' -f (Get-Date), $level, $text
  Write-Host $line -ForegroundColor $colors[$level]
  try { Add-Content -LiteralPath $log -Value $line -Encoding UTF8 } catch { }
  if ($level -eq 'FAIL') { $script:fails++ }
  if ($level -eq 'WARN') { $script:warns++ }
}
function Step([string]$text) { Write-Host ''; Say 'STEP' ('==== ' + $text + ' ====') }

# FIFA 21 / FIFA 20 host ports used by Anti Revival.
$tcpPorts = 42230, 44321, 8090, 42232, 10853, 17502, 44322
$udpPorts = @(17502) + (31000..31019)
# A hosts line is "foreign" when it sends an EA redirector name to another address and is not Anti Revival's own line.
function Is-Foreign([string]$line) {
  $t = $line.Trim()
  if ($t -eq '' -or $t.StartsWith('#')) { return $false }
  if ($t -match '#\s*anti-revival') { return $false }
  $parts = ($t -split '#')[0].Trim() -split '\s+'
  if ($parts.Count -lt 2) { return $false }
  if ($parts[0] -in @('127.0.0.1', '::1')) { return $false }
  return [bool]($parts | Select-Object -Skip 1 | Where-Object { $_ -match 'gosredirector|spring18' })
}

try {
  Step 'Anti Revival network fix'
  Say 'INFO' ('Log file: ' + $log)
  Say 'INFO' ('Windows: ' + [Environment]::OSVersion.VersionString + '   PC: ' + $env:COMPUTERNAME)
  if ($test) { Say 'WARN' 'TEST MODE: using a test hosts file, no firewall or DNS changes.' }
  else {
    $admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    if ($admin) { Say 'OK' 'Running as administrator.' } else { Say 'FAIL' 'Not running as administrator. Right-click this file and choose "Run as administrator".'; throw 'administrator rights are required' }
  }

  # ---------------------------------------------------------------- 1. programs
  Step '1/5  Programs that must be closed'
  foreach ($name in 'FIFA21', 'FIFA20') {
    $p = Get-Process -Name $name -ErrorAction SilentlyContinue
    if ($p) { Say 'WARN' ("$name.exe is running (PID " + ($p.Id -join ',') + '). Close the game before hosting or joining again.') }
    else { Say 'OK' "$name.exe is not running." }
  }
  $launcher = Get-Process | Where-Object { $_.ProcessName -like 'Anti Revival*' -or $_.ProcessName -like 'AntiRevival*' }
  if ($launcher) { Say 'INFO' 'Anti Revival Launcher is open: press STOP & RESTORE in it before playing again (it can stay open).' }

  # ---------------------------------------------------------------- 2. hosts file
  Step '2/5  Windows hosts file'
  Say 'INFO' ('File: ' + $hosts)
  if (-not (Test-Path -LiteralPath $hosts)) { Say 'FAIL' 'The hosts file does not exist.'; throw 'hosts file missing' }
  $item = Get-Item -LiteralPath $hosts -Force
  if ($item.IsReadOnly) {
    try { $item.IsReadOnly = $false; Say 'FIX' 'The hosts file was read-only; made it writable.' }
    catch { Say 'FAIL' ('Could not remove read-only: ' + $_.Exception.Message) }
  } else { Say 'OK' 'The hosts file is writable.' }

  $lines = [IO.File]::ReadAllLines($hosts)
  Say 'INFO' ("The hosts file has $($lines.Count) lines.")
  $foreign = @($lines | Where-Object { Is-Foreign $_ })
  $ours = @($lines | Where-Object { $_ -match '#\s*anti-revival' })
  if ($ours.Count) { Say 'INFO' ("$($ours.Count) Anti Revival line(s) present (they are removed by STOP & RESTORE; left as they are).") }
  if ($foreign.Count -eq 0) {
    Say 'OK' 'No other program redirects the FIFA servers. Nothing to change.'
  } else {
    Say 'WARN' ("$($foreign.Count) line(s) send FIFA to another server:")
    foreach ($l in $foreign) { Say 'INFO' ('    ' + $l.Trim()) }
    $backup = $hosts + ('.antirevival-{0:yyyyMMdd-HHmmss}.bak' -f (Get-Date))
    Copy-Item -LiteralPath $hosts -Destination $backup -Force
    Say 'OK' ('Backup saved: ' + $backup)
    $new = foreach ($l in $lines) { if (Is-Foreign $l) { '# ' + $l + '   # disabled by Anti Revival fix' } else { $l } }
    $written = $false
    for ($try = 1; $try -le 5 -and -not $written; $try++) {
      try { [IO.File]::WriteAllLines($hosts, [string[]]$new, [Text.Encoding]::ASCII); $written = $true }
      catch { Say 'WARN' ("Write attempt $try failed: " + $_.Exception.Message); Start-Sleep -Seconds 2 }
    }
    if (-not $written) {
      Say 'FAIL' 'Could not write the hosts file. An antivirus may protect it: allow the change or pause its "hosts file protection", then run this again.'
    } else {
      $check = @([IO.File]::ReadAllLines($hosts) | Where-Object { Is-Foreign $_ })
      if ($check.Count -eq 0) { Say 'FIX' ("Disabled $($foreign.Count) line(s) by putting # in front of them.") }
      else { Say 'FAIL' ('The change did not stick; still active: ' + ($check -join ' | ')) }
    }
  }
  if (-not $test) {
    try { ipconfig /flushdns | Out-Null; Say 'OK' 'DNS cache cleared.' } catch { Say 'WARN' ('DNS flush failed: ' + $_.Exception.Message) }
  }
  Say 'INFO' 'Watching the hosts file for 15 seconds (another program may add the lines back)...'
  $readded = @()
  for ($i = 0; $i -lt 5; $i++) {
    Start-Sleep -Seconds 3
    $readded = @([IO.File]::ReadAllLines($hosts) | Where-Object { Is-Foreign $_ })
    if ($readded.Count) { break }
  }
  if ($readded.Count) {
    Say 'FAIL' 'Another running program added the lines back:'
    foreach ($l in $readded) { Say 'INFO' ('    ' + $l.Trim()) }
    Say 'INFO' '    Close or uninstall the other FIFA launcher/server tool (also check Task Manager > Startup apps), then run this again.'
  } else { Say 'OK' 'The hosts file stayed clean.' }

  # ---------------------------------------------------------------- 3. firewall
  Step '3/5  Windows Firewall (needed only on the PC that hosts)'
  if ($test) { Say 'INFO' 'Skipped in test mode.' }
  else {
    $fw = Get-Service -Name MpsSvc -ErrorAction SilentlyContinue
    if ($fw -and $fw.Status -eq 'Running') { Say 'OK' 'Windows Firewall service is running.' } else { Say 'WARN' 'Windows Firewall service is not running (rules cannot be checked).' }
    $launcherRules = @(Get-NetFirewallRule -Group 'Anti Revival FIFA 21 Host' -ErrorAction SilentlyContinue | Where-Object { $_.Enabled -eq 'True' })
    if ($launcherRules.Count) { Say 'OK' ("The launcher's own FIFA 21 host rules exist ($($launcherRules.Count) enabled).") }
    foreach ($rule in @(
        @{ Name = 'Anti Revival FIFA Host TCP (fix)'; Protocol = 'TCP'; Ports = $tcpPorts },
        @{ Name = 'Anti Revival FIFA Host UDP (fix)'; Protocol = 'UDP'; Ports = @('17502', '31000-31019') })) {
      $existing = Get-NetFirewallRule -DisplayName $rule.Name -ErrorAction SilentlyContinue
      if ($existing) { Say 'OK' ("Rule already present: " + $rule.Name) ; continue }
      try {
        New-NetFirewallRule -DisplayName $rule.Name -Direction Inbound -Action Allow -Protocol $rule.Protocol -LocalPort ($rule.Ports | ForEach-Object { "$_" }) -RemoteAddress LocalSubnet -Profile Any | Out-Null
        Say 'FIX' ("Added firewall rule: " + $rule.Name + ' (' + $rule.Protocol + ' ' + (($rule.Ports | ForEach-Object { "$_" }) -join ',') + ', local network and ZeroTier only)')
      } catch { Say 'FAIL' ('Could not add firewall rule ' + $rule.Name + ': ' + $_.Exception.Message) }
    }
  }

  # ---------------------------------------------------------------- 4. ports
  Step '4/5  Ports used by Anti Revival'
  $busy = 0
  foreach ($port in $tcpPorts) {
    $c = @(Get-NetTCPConnection -State Listen -LocalPort $port -ErrorAction SilentlyContinue)
    if ($c.Count -eq 0) { continue }
    $busy++
    foreach ($pidValue in ($c.OwningProcess | Sort-Object -Unique)) {
      $proc = Get-Process -Id $pidValue -ErrorAction SilentlyContinue
      $path = try { $proc.Path } catch { $null }
      if ($path -and $path -like '*AntiRevival*') { Say 'INFO' ("TCP $port is used by Anti Revival itself ($($proc.ProcessName), PID $pidValue): fine while a session runs.") }
      else { Say 'WARN' ("TCP $port is used by " + $(if ($proc) { "$($proc.ProcessName) (PID $pidValue) $path" } else { "PID $pidValue" }) + '. Close that program before hosting.') }
    }
  }
  foreach ($port in $udpPorts) {
    $u = @(Get-NetUDPEndpoint -LocalPort $port -ErrorAction SilentlyContinue)
    if ($u.Count -eq 0) { continue }
    $busy++
    $proc = Get-Process -Id $u[0].OwningProcess -ErrorAction SilentlyContinue
    $path = try { $proc.Path } catch { $null }
    if ($path -and $path -like '*AntiRevival*') { Say 'INFO' ("UDP $port is used by Anti Revival itself.") }
    else { Say 'WARN' ("UDP $port is used by " + $(if ($proc) { "$($proc.ProcessName) (PID $($proc.Id))" } else { 'another program' }) + '.') }
  }
  if ($busy -eq 0) { Say 'OK' ('All Anti Revival ports are free (TCP ' + ($tcpPorts -join ',') + '; UDP 17502, 31000-31019).') }

  # ---------------------------------------------------------------- 5. network
  Step '5/5  Network'
  $route = Get-NetRoute -DestinationPrefix '0.0.0.0/0' -ErrorAction SilentlyContinue | Sort-Object { $_.RouteMetric + $_.InterfaceMetric } | Select-Object -First 1
  if ($route) {
    $adapter = Get-NetAdapter -InterfaceIndex $route.ifIndex -ErrorAction SilentlyContinue
    $desc = "$($adapter.Name) / $($adapter.InterfaceDescription)"
    if ($desc -match 'tun|tap|wintun|wireguard|vpn|nekoray|clash|v2ray|warp|sing-box|proxy') { Say 'WARN' ("Internet traffic goes through a VPN/proxy tunnel: $desc. Turn it off while playing (it breaks ZeroTier and adds lag).") }
    else { Say 'OK' ("Internet goes through: $desc") }
  } else { Say 'WARN' 'No internet route found.' }
  foreach ($ip in Get-NetIPAddress -AddressFamily IPv4 -ErrorAction SilentlyContinue | Where-Object { $_.IPAddress -notlike '127.*' -and $_.IPAddress -notlike '169.254.*' }) {
    $a = Get-NetAdapter -InterfaceIndex $ip.InterfaceIndex -ErrorAction SilentlyContinue
    Say 'INFO' ("Address $($ip.IPAddress) on $($a.Name) ($($a.InterfaceDescription))")
  }
  $zt = Get-NetAdapter -ErrorAction SilentlyContinue | Where-Object { $_.InterfaceDescription -like '*ZeroTier*' }
  if ($zt) { Say 'INFO' ('ZeroTier adapter: ' + $zt.Status) } else { Say 'INFO' 'ZeroTier is not installed (only needed for ZeroTier play).' }
}
catch {
  Say 'FAIL' ('Stopped: ' + $_.Exception.Message + '  (line ' + $_.InvocationInfo.ScriptLineNumber + ')')
}

Write-Host ''
if ($script:fails -eq 0) { Say 'OK' ("DONE: no errors ($script:warns warning(s)). Open Anti Revival and press HOST & PLAY or JOIN & PLAY again.") }
else { Say 'FAIL' ("DONE WITH $script:fails ERROR(S) and $script:warns warning(s). Read the red lines above; send the log file if you need help: $log") }
