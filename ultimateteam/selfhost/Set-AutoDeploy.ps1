<#
.SYNOPSIS
Sets up automatic deploys from main for a self-hosted server, in one run on the operator's PC (vps-setup.md,
"Automatic deploys from main").

.DESCRIPTION
1. Creates the repository's "production" environment, limited to the main branch (and stops here if GitHub refuses).
2. Makes a dedicated SSH key for GitHub (no passphrase) in a temporary folder.
3. Authorises its public half for the deploy user on the VPS, over the SSH login that already works from this PC, reads
   the VPS's host key there, and checks that the new key logs in and finds the deploy folder.
4. Stores the secrets VPS_SSH_KEY and VPS_KNOWN_HOSTS and the variables VPS_HOST, VPS_USER and VPS_DEPLOY_DIR in the
   environment.
5. Deletes the private key from this PC; GitHub keeps the only copy.

Needs the GitHub CLI, signed in to an account that administers the repository (gh auth login), and ssh.

.EXAMPLE
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Set-AutoDeploy.ps1 -Server 203.0.113.10 -Repository owner/repo
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Server,
    [Parameter(Mandatory)][string]$Repository,
    [string]$User = 'pifa',
    [string]$DeployDir = '/opt/pifa21/ultimateteam/deploy'
)
$ErrorActionPreference = 'Stop'

if ($Server -notmatch '^[A-Za-z0-9.:-]+$') { throw "Server must be a host name or IP address, not '$Server'." }
if ($Repository -notmatch '^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$') { throw "Repository must look like owner/name, not '$Repository'." }
if ($User -notmatch '^[a-z_][a-z0-9_-]*$') { throw "User must be a Linux user name, not '$User'." }
if ($DeployDir -notmatch '^/[A-Za-z0-9._/-]+$') { throw "DeployDir must be an absolute path on the VPS, not '$DeployDir'." }
foreach ($tool in @('gh', 'ssh', 'ssh-keygen')) {
    if (-not (Get-Command $tool -ErrorAction SilentlyContinue)) {
        if ($tool -eq 'gh') { throw "The GitHub CLI is missing. Install it (winget install --id GitHub.cli), open a new window, run 'gh auth login', then run this again." }
        throw "$tool is missing. Windows: Settings > System > Optional features > OpenSSH Client."
    }
}

function Invoke-Native([string]$What, [scriptblock]$Command) {
    $output = & $Command
    if ($LASTEXITCODE -ne 0) { throw "$What failed (exit code $LASTEXITCODE)." }
    return $output
}

Write-Host "1/5 Checking GitHub access to $Repository"
& gh auth status *> $null
if ($LASTEXITCODE -ne 0) { throw "The GitHub CLI is not signed in. Run 'gh auth login', then run this again." }
$admin = Invoke-Native 'Reading the repository' { gh api "repos/$Repository" --jq '.permissions.admin' }
if ("$admin".Trim() -ne 'true') { throw "The signed-in GitHub account cannot change settings of $Repository (admin access is needed)." }

Write-Host "2/5 Creating the production environment, limited to main"
# Fields as arguments, not JSON piped to --input: Windows PowerShell 5.1 puts a UTF-8 BOM in front of text it pipes to
# a program, and GitHub rejects that body as "Problems parsing JSON" (HTTP 400).
gh api -X PUT "repos/$Repository/environments/production" -F 'deployment_branch_policy[protected_branches]=false' `
    -F 'deployment_branch_policy[custom_branch_policies]=true' | Out-Null
if ($LASTEXITCODE -ne 0) {
    throw ("GitHub refused to create the production environment. A private repository on GitHub Free cannot use " +
        "environments; nothing was changed on the server. Tell Claude this message to choose another way.")
}
$policies = Invoke-Native 'Reading branch rules' { gh api "repos/$Repository/environments/production/deployment-branch-policies" --jq '.branch_policies[].name' }
if (@($policies) -notcontains 'main') {
    Invoke-Native 'Limiting deploys to main' { gh api -X POST "repos/$Repository/environments/production/deployment-branch-policies" -f name=main -f type=branch } | Out-Null
}

Write-Host "3/5 Making a deploy key and authorising it for $User@$Server"
$work = Join-Path ([IO.Path]::GetTempPath()) ('pifa21-deploy-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
try {
    $key = Join-Path $work 'pifa21-deploy'
    # Windows PowerShell drops an empty argument, so -N "" reaches ssh-keygen through cmd there.
    if ($env:OS -eq 'Windows_NT') {
        Invoke-Native 'ssh-keygen' { cmd.exe /d /c "ssh-keygen -q -t ed25519 -f `"$key`" -N `"`" -C github-deploy" } | Out-Null
    } else {
        Invoke-Native 'ssh-keygen' { ssh-keygen -q -t ed25519 -f $key -N '' -C github-deploy } | Out-Null
    }
    $public = (Get-Content -LiteralPath "$key.pub" -Raw).Trim()
    if ($public -notmatch '^ssh-ed25519 [A-Za-z0-9+/=]+ github-deploy$') { throw 'ssh-keygen wrote an unexpected public key.' }

    # The public key travels as a command argument (one quoted line, checked above); nothing else reaches the shell.
    Invoke-Native "Authorising the key on $Server" {
        ssh -o BatchMode=yes "$User@$Server" "umask 077; mkdir -p ~/.ssh; grep -qxF '$public' ~/.ssh/authorized_keys 2>/dev/null || echo '$public' >> ~/.ssh/authorized_keys"
    } | Out-Null
    $hostKey = "$(Invoke-Native "Reading the host key of $Server" { ssh -o BatchMode=yes "$User@$Server" 'cat /etc/ssh/ssh_host_ed25519_key.pub' })".Trim()
    $hostParts = $hostKey -split '\s+'
    if ($hostParts.Count -lt 2 -or $hostParts[0] -ne 'ssh-ed25519') { throw "Unexpected host key from $Server`: $hostKey" }
    $knownHosts = "$Server $($hostParts[0]) $($hostParts[1])"
    # The new key must work on its own before GitHub gets it.
    & ssh -o BatchMode=yes -o IdentitiesOnly=yes -i $key "$User@$Server" "test -f '$DeployDir/.env' && test -f '$DeployDir/compose.yaml'"
    if ($LASTEXITCODE -eq 255) { throw "The new key does not log in to $User@$Server; nothing was stored in GitHub." }
    if ($LASTEXITCODE -ne 0) { throw "$DeployDir on $Server has no .env and compose.yaml; check -DeployDir. Nothing was stored in GitHub." }

    Write-Host "4/5 Storing the key and settings in the production environment"
    # The key file goes to gh as its own bytes on stdin. Piped through PowerShell it would gain a BOM and a trailing CRLF,
    # and the runner's ssh then rejects the key (Permission denied (publickey)).
    if ($env:OS -eq 'Windows_NT') {
        cmd.exe /d /c "gh secret set VPS_SSH_KEY --env production --repo $Repository < `"$key`""
    } else {
        sh -c 'exec gh secret set VPS_SSH_KEY --env production --repo "$1" < "$2"' sh $Repository $key
    }
    if ($LASTEXITCODE -ne 0) { throw 'Storing VPS_SSH_KEY failed.' }
    Invoke-Native 'Storing VPS_KNOWN_HOSTS' { gh secret set VPS_KNOWN_HOSTS --env production --repo $Repository --body $knownHosts }
    foreach ($pair in @(@('VPS_HOST', $Server), @('VPS_USER', $User), @('VPS_DEPLOY_DIR', $DeployDir))) {
        Invoke-Native "Storing $($pair[0])" { gh variable set $pair[0] --env production --repo $Repository --body $pair[1] }
    }
} finally {
    Write-Host '5/5 Deleting the private key from this PC (GitHub keeps the only copy)'
    Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host ''
Write-Host "Done. Repository settings, production environment, now holds:" -ForegroundColor Green
& gh secret list --env production --repo $Repository
& gh variable list --env production --repo $Repository
Write-Host "Merging to main now deploys to $User@$Server`:$DeployDir. Watch the run under the repository's Actions tab."
