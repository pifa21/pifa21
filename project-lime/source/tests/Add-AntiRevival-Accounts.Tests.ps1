$ErrorActionPreference = 'Stop'
$tool = Join-Path (Split-Path $PSScriptRoot -Parent) 'release-docs\Add-AntiRevival-Accounts.bat'
if ($PSVersionTable.PSVersion.Major -lt 6) {
    Add-Type -AssemblyName System.Web.Extensions
    $testJson = New-Object System.Web.Script.Serialization.JavaScriptSerializer
    $testJson.MaxJsonLength = 10485760
    $testJson.RecursionLimit = 100
}
function Read-TestJson([string]$path) {
    $raw = [IO.File]::ReadAllText($path)
    if ($PSVersionTable.PSVersion.Major -ge 6) { return (ConvertFrom-Json -AsHashtable -InputObject $raw) }
    return $testJson.DeserializeObject($raw)
}
function Invoke-AccountTool([string]$name) {
    $env:AR_ACCOUNTS_NAME = $name
    & $tool
}

$testRoot = Join-Path ([IO.Path]::GetTempPath()) ('AntiRevival-accounts-test-' + [guid]::NewGuid().ToString('N'))
$oldTest = $env:AR_ACCOUNTS_TEST
$oldRoot = $env:AR_ACCOUNTS_ROOT
$oldLog = $env:AR_ACCOUNTS_LOGDIR
$oldName = $env:AR_ACCOUNTS_NAME
try {
    $env:AR_ACCOUNTS_TEST = '1'
    $env:AR_ACCOUNTS_ROOT = $testRoot
    $env:AR_ACCOUNTS_LOGDIR = Join-Path $testRoot 'logs'
    $fifa20 = Join-Path $testRoot 'FIFA20Online'
    $fifa21 = Join-Path $testRoot 'FIFA21Online'
    New-Item -ItemType Directory -Path $fifa20, $fifa21 -Force | Out-Null
    $fifa20Settings = Join-Path $fifa20 'settings.json'
    $fifa21Settings = Join-Path $fifa21 'settings.json'
    $original20 = '{"HostAddress":"first","hostAddress":"second","hostAccount":"HeftyBoy","keep":{"nested":true},"accounts":["playerA","ASOULJASDREAM","asouljadream","HeftyBoy","playerA"]}'
    $original21 = '{"accounts":["saved21","heftyboy","asouljasdream","jake","JAKE"],"guestAccount":"asouljadream","keepNumber":42}'
    [IO.File]::WriteAllText($fifa20Settings, $original20)
    [IO.File]::WriteAllText($fifa21Settings, $original21)

    Invoke-AccountTool 'Cesar'
    $updated20 = Read-TestJson $fifa20Settings
    $updated21 = Read-TestJson $fifa21Settings
    foreach ($accounts in @($updated20['accounts'], $updated21['accounts'])) {
        if (@($accounts | Where-Object { $_ -ieq 'Cesar' }).Count -ne 1) { throw 'The typed account should appear exactly once in both games.' }
        foreach ($retired in @('HeftyBoy', 'asouljasdream', 'asouljadream')) {
            if (@($accounts | Where-Object { $_ -ieq $retired }).Count -ne 0) { throw "Retired account '$retired' should be removed from both games." }
        }
    }
    if (@($updated20['accounts'] | Where-Object { $_ -ieq 'playerA' }).Count -ne 1 -or @($updated21['accounts'] | Where-Object { $_ -ieq 'saved21' }).Count -ne 1) { throw 'Unrelated saved account names must be retained and deduplicated.' }
    if (@($updated21['accounts'] | Where-Object { $_ -ieq 'jake' }).Count -ne 1) { throw 'An unrelated saved account should remain and duplicate casing should collapse.' }
    if ($updated20['HostAddress'] -ne 'first' -or $updated20['hostAddress'] -ne 'second' -or -not $updated20['keep']['nested'] -or $updated21['keepNumber'] -ne 42) { throw 'Unrelated settings were not preserved.' }
    if ($updated20['hostAccount'] -ne 'kevin' -or $updated21['guestAccount'] -ne 'regeed') { throw 'Retired selections were not moved to safe defaults.' }
    $backup20 = Get-ChildItem -LiteralPath $fifa20 -Filter 'settings.json.bak-accounts-*' | Select-Object -First 1
    $backup21 = Get-ChildItem -LiteralPath $fifa21 -Filter 'settings.json.bak-accounts-*' | Select-Object -First 1
    if (-not $backup20 -or -not $backup21) { throw 'Each changed existing settings file should have a backup.' }
    if ([IO.File]::ReadAllText($backup20.FullName) -ne $original20 -or [IO.File]::ReadAllText($backup21.FullName) -ne $original21) { throw 'Backups should exactly preserve the original settings files.' }

    Invoke-AccountTool 'Cesar'
    if (@(Get-ChildItem -LiteralPath $fifa20 -Filter 'settings.json.bak-accounts-*').Count -ne 1 -or @(Get-ChildItem -LiteralPath $fifa21 -Filter 'settings.json.bak-accounts-*').Count -ne 1) { throw 'Repeating the same request must not create backups or rewrite settings.' }

    Invoke-AccountTool 'GuestUser9'
    foreach ($path in @($fifa20Settings, $fifa21Settings)) {
        $settings = Read-TestJson $path
        if (@($settings['accounts'] | Where-Object { $_ -ieq 'GuestUser9' }).Count -ne 1) { throw 'Each newly typed name should be saved once in both games.' }
    }

    $backup21BeforeMissingFile = @(Get-ChildItem -LiteralPath $fifa21 -Filter 'settings.json.bak-accounts-*').Count
    Remove-Item -LiteralPath $fifa21Settings
    Invoke-AccountTool 'NewUser9'
    $created21 = Read-TestJson $fifa21Settings
    if (@($created21['accounts']).Count -ne 1 -or @($created21['accounts'] | Where-Object { $_ -ieq 'NewUser9' }).Count -ne 1) { throw 'A missing FIFA 21 settings file should be created with the typed name.' }
    if (@(Get-ChildItem -LiteralPath $fifa21 -Filter 'settings.json.bak-accounts-*').Count -ne $backup21BeforeMissingFile) { throw 'A missing settings file should not produce an extra backup.' }

    [IO.File]::WriteAllText($fifa20Settings, '{ invalid json')
    Invoke-AccountTool 'SafeUser9'
    if ([IO.File]::ReadAllText($fifa20Settings) -ne '{ invalid json') { throw 'Invalid JSON must be left unchanged.' }
    $validOtherGame = Read-TestJson $fifa21Settings
    if (@($validOtherGame['accounts'] | Where-Object { $_ -ieq 'SafeUser9' }).Count -ne 1) { throw 'An unsafe FIFA 20 file should not prevent updating the valid FIFA 21 file.' }

    $beforeInvalidFifa21 = [IO.File]::ReadAllText($fifa21Settings)
    Invoke-AccountTool 'asouljadream'
    if ([IO.File]::ReadAllText($fifa20Settings) -ne '{ invalid json' -or [IO.File]::ReadAllText($fifa21Settings) -ne $beforeInvalidFifa21) { throw 'A retired name must be rejected without changing either game settings file.' }
    Write-Host 'PASS: typed account persistence in FIFA 20/21, retired-name removal/rejection, idempotence, backups, unrelated settings, missing files, and malformed JSON.' -ForegroundColor Green
} finally {
    if ($null -eq $oldTest) { Remove-Item Env:AR_ACCOUNTS_TEST -ErrorAction SilentlyContinue } else { $env:AR_ACCOUNTS_TEST = $oldTest }
    if ($null -eq $oldRoot) { Remove-Item Env:AR_ACCOUNTS_ROOT -ErrorAction SilentlyContinue } else { $env:AR_ACCOUNTS_ROOT = $oldRoot }
    if ($null -eq $oldLog) { Remove-Item Env:AR_ACCOUNTS_LOGDIR -ErrorAction SilentlyContinue } else { $env:AR_ACCOUNTS_LOGDIR = $oldLog }
    if ($null -eq $oldName) { Remove-Item Env:AR_ACCOUNTS_NAME -ErrorAction SilentlyContinue } else { $env:AR_ACCOUNTS_NAME = $oldName }
    Remove-Item -LiteralPath $testRoot -Recurse -Force -ErrorAction SilentlyContinue
}
