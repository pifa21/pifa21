# Anti Revival — Project Lime: central VPS platform (FIFA 20 + FIFA 21)

One launcher, two games, one server. Every club, match and admin action lives on the Azure Ubuntu VPS
(`20.217.82.57`, private `172.16.0.4`). Players never host and never connect to each other: both game servers refuse
to start a match without their own relay, and the VPS launcher edition only joins the VPS.

| Part | Where |
|---|---|
| Source of truth | this folder, `github.com/kevthedev10/project-lime` (`main`); proposed to `github.com/not-lime/pifa21` as PR #10 (branch `feat/project-lime-platform`, never `main`) |
| Player launcher | the one launcher: GitHub release `v4.0.0` of `github.com/kevthedev10/project-lime` (built into `source\SEND TO PLAYERS\4.0.0`): FIFA 20 + FIFA 21, account + Play, no updater, no LAN/ZeroTier, every account (kevin, regeed, kxyn, Cesar, jake, Lime, or a typed name) |
| VPS services | systemd: `ar21-server`, `ar21-redirector`, `ar20-server`, `postgresql` (PostgreSQL 18) |
| VPS secrets | `/etc/antirevival/fifa21.env`, `/etc/antirevival/fifa20.env` (root:antirevival, mode 640) — never in Git |

## 1. What runs on the VPS

| Service | Program | Ports (public) |
|---|---|---|
| `ar21-server` | FIFA 21 server (C#, Linux build of `fifa21-server-src`), PostgreSQL database `ar21` | TCP 44321 Blaze, 8090 FUT, 42232 EASW, 10853 SSF, 17502 QoS; UDP 17502 QoS, 31000-31019 relay |
| `ar21-redirector` | FIFA 21 TLS redirector | TCP 42230 |
| `ar20-server` | FIFA 20 server (Python 3.12 venv, `fifa20-online`), PostgreSQL database `antirevival20` | TCP 44322 bridge; UDP 17503 QoS, 31100-31119 relay |
| Admin Panel FIFA 21 | inside `ar21-server` | loopback 127.0.0.1:18448 only |
| Admin Panel FIFA 20 | inside `ar20-server` | loopback 127.0.0.1:18460 only |

Files: `/opt/antirevival/fifa21/{bin,data,certs,config,runtime}` and `/opt/antirevival/fifa20/{venv,fifa20-online,home}`,
owned by the system user `antirevival`. The servers' TLS certificates were generated on the VPS (`generate-certs`,
`host-prepare`); the launcher's built-in codes carry their public parts.

**Firewalls.** The VPS (ufw) allows only SSH 22 and the game ports above. **Azure's network security group must allow
the same inbound ports** (Azure portal → the VM → Networking → Add inbound port rule):

| Name | Protocol | Ports |
|---|---|---|
| ar-fifa21-tcp | TCP | 42230,44321,8090,42232,10853,17502 |
| ar-fifa21-udp | UDP | 17502,31000-31019 |
| ar-fifa20-tcp | TCP | 44322 |
| ar-fifa20-udp | UDP | 17503,31100-31119 |

## 2. Admin Panels (owner)

The panels listen only on the VPS itself; reach them through an encrypted SSH tunnel (no public web port, so no HTTPS
certificate is needed):

```powershell
ssh -i $HOME\.ssh\<your key> -N -L 18448:127.0.0.1:18448 -L 18460:127.0.0.1:18460 azureuser@20.217.82.57
```
Then open `http://127.0.0.1:18448/panel/` (FIFA 21, sign in as `kevin`) and `http://127.0.0.1:18460/` (FIFA 20). Every
change is made and stored by the VPS. The owner remote panel tools (`tools\Tools 21`, `tools\Tools 20`, with the
owner key) also work against the VPS once the Azure ports are open.

## 3. Operations (on the VPS, `ssh azureuser@20.217.82.57`)

| Task | Command |
|---|---|
| Status | `systemctl status ar21-server ar21-redirector ar20-server postgresql` |
| Live logs | `journalctl -fu ar21-server` / `journalctl -fu ar20-server` |
| Restart | `sudo systemctl restart ar21-server ar21-redirector ar20-server` |
| Stop / start | `sudo systemctl stop …` / `sudo systemctl start …` (all start by themselves after a reboot) |
| Backup now | `sudo /usr/local/sbin/antirevival-backup` (nightly at 03:30 by `/etc/cron.d/antirevival-backup`; 14 days kept in `/var/backups/antirevival`) |
| Restore | `sudo systemctl stop ar21-server ar20-server` then `sudo -u postgres pg_restore --clean -d ar21 /var/backups/antirevival/ar21-<stamp>.dump` (and `antirevival20`), then start them |
| Health | the server logs print `READY` and, every minute, `METRICS online_users=… active_games=…` (FIFA 20) |

**Update the FIFA 21 server:** build `dotnet publish src/Aurora21.UltimateTeam.Server -c Release -r linux-x64 --self-contained -p:PublishSingleFile=true -o out` in `source\fifa21-server-src`, copy `out/Aurora21-UltimateTeam-Server` to the VPS, back up, then
`sudo install -m 755 Aurora21-UltimateTeam-Server /opt/antirevival/fifa21/bin/ && sudo systemctl restart ar21-server`
(database migrations run by themselves at start). **Update FIFA 20:** copy the changed `fifa20-online` files to
`/opt/antirevival/fifa20/fifa20-online/` and `sudo systemctl restart ar20-server`. Never update while players are in matches.

**Fresh install** (another VPS): install PostgreSQL 18 (PGDG), create the `ar21` and `antirevival20` roles and
databases (`GRANT SET ON PARAMETER session_replication_role TO antirevival20;`), write the two env files, copy the
programs, run `generate-certs` / `host-prepare`, then `deploy/linux/install-fifa21-services.sh` (with `PUBLIC_IP`),
`deploy/linux/install-fifa20-service.sh` and `deploy/linux/backup-databases.sh` (as cron).

## 4. Building the launcher

Requirements: .NET 10 SDK; `_build-tools\pyinstaller-venv` (FIFA 20 server program); `source\python` and
`source\fifa21-online\postgres` (bundled runtimes — taken from a release, not in Git); the game certificates in
`source\fifa21-online\runtime-source\certs` and `source\fifa20-online\runtime-source\certs` (also from a release).

The launcher (Play only, every account, FIFA 20 + FIFA 21; the publish script refuses to run without the codes):
```powershell
cd source
$env:VpsFifa21Code = '<AR21 code of the VPS>'      # AR21:20.217.82.57:<gos2015 modulus>:<ULTIMATETEAM21_ACCOUNT_CLAIM_TOKEN>
$env:VpsFifa20Code = '<AR20 account code of the VPS>'   # the accountCode printed by host-prepare on the VPS
$env:VpsFifa20QosPort = '17503'
.\Publish-AntiRevival-Launcher.ps1 -Version 4.0.1 -OutputDirectory 'SEND TO PLAYERS\4.0.1'
```
The codes come from the VPS (they are not stored in Git).

Tests: `dotnet test` in `source\launcher-tests`; `python -m unittest discover -s fifa20-tests` in `source`;
FIFA 21 server: `dotnet test tests/Aurora21.UltimateTeam.Tests` in `source\fifa21-server-src`
(`ULTIMATETEAM_POSTGRES_ROOT` = `source\fifa21-online\postgres`).
