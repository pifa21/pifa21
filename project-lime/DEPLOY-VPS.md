# Anti Revival — Project Lime: central VPS platform (FIFA 20 + FIFA 21)

One launcher, two games, one server. Every club, match and admin action lives on the Azure Ubuntu VPS
(`20.217.82.57`, private `172.16.0.4`). Players never host and never connect to each other: both game servers refuse
to start a match without their own relay, and the VPS launcher edition only joins the VPS.

| Part | Where |
|---|---|
| Source of truth | this folder, `github.com/kevthedev10/project-lime` (`main`); proposed to `github.com/not-lime/pifa21` as PR #10 (branch `feat/project-lime-platform`, never `main`) |
| Player launcher | ONE launcher, `source\SEND TO PLAYERS\Anti Revival Launcher.exe`, also at `http://20.217.82.57/launcher/Anti-Revival-Launcher.exe` and the GitHub release `launcher` (private repo: owner only). It updates itself in place at every start (only changed files). FIFA 20 + FIFA 21, account + Play, Overview, Settings, Diagnostics; every account |
| VPS services | systemd: `ar21-server`, `ar21-redirector`, `ar20-server`, `ar-downloads`, `postgresql` (PostgreSQL 18) |
| VPS secrets | `/etc/antirevival/fifa21.env`, `/etc/antirevival/fifa20.env` (root:antirevival, mode 640) — never in Git |

## 1. What runs on the VPS

| Service | Program | Ports (public → where it listens) |
|---|---|---|
| `ar21-server` | FIFA 21 server (C#, Linux build of `fifa21-server-src`), PostgreSQL database `ar21` | TCP 18443 → Blaze 44321, 18444 → FUT 8090, 18445 → EASW 42232, 18446 → SSF 10853, 17502 QoS; UDP 17502 QoS, 31000-31019 relay |
| `ar21-redirector` | FIFA 21 TLS redirector | TCP 42230 |
| `ar20-server` | FIFA 20 server (Python 3.12 venv, `fifa20-online`), PostgreSQL database `antirevival20` | TCP 443 → bridge 44322; UDP 31099 QoS, 31050-31069 relay (`host-settings.json`: `advertised_qos_port`, `gameplay_relay_port_start/end`) |
| `ar-downloads` | launcher downloads and `latest.json` (`deploy/linux/install-downloads.sh`) | TCP 80 |
| Admin Panel FIFA 21 | inside `ar21-server` | loopback 127.0.0.1:18448 only |
| Admin Panel FIFA 20 | inside `ar20-server` | loopback 127.0.0.1:18460 only |

The "→" ports are forwarded by `deploy/linux/vps-port-map.sh` (iptables NAT in `/etc/ufw/before.rules`, kept across reboots), so
the servers keep their own ports while the public side fits the Azure rules. The launcher knows the public ports
(`VpsEdition.Fifa21Port`, the AR20 code's port 443, `VpsFifa20QosPort` 31099); the game itself only talks to 127.0.0.1.

Files: `/opt/antirevival/fifa21/{bin,data,certs,config,runtime}`, `/opt/antirevival/fifa20/{venv,fifa20-online,home}` and
`/opt/antirevival/downloads/launcher`, owned by the system user `antirevival`. The servers' TLS certificates were generated
on the VPS (`generate-certs`, `host-prepare`); the launcher's built-in codes carry their public parts.

**Firewalls.** The VPS (ufw) allows only SSH 22 and the ports above. The Azure network security group (owner's rules,
2026-11-01) lets in exactly what is needed:

| Name | Protocol | Ports |
|---|---|---|
| HTTP / HTTPS | TCP | 80, 443 |
| gametcp | TCP | 42230, 18443-18446, 17502 |
| gameudp | UDP | 17502, 31000-31099 |

**Players behind a VPN.** A VPN/proxy tunnel (NekoRay TUN, …) makes every game packet take the proxy's detour: measured
2026-11-01, 665 ms median UDP and 2.5 s per FUT request through NekoRay, against 88 ms and 0.18 s direct. On Play the
launcher adds a host route that sends only the server's address through the physical adapter (one Windows approval; gone
after a restart); Diagnostics shows the route.

## 2. Admin Panels (owner)

**One click:** in **Anti Revival Tools** (`Anti Revival Tools.exe` in the project root), *Admin Panel* under FIFA 21 or
FIFA 20 opens the tunnel and the panel (kept until the app closes). Without the app: `tools\scripts\Open Admin Panels (VPS).cmd`.
Both need the owner key `%USERPROFILE%\.ssh\antirevival_vps`. The panels' sign-in name and password are set in the app under
*Admin sign-in* (only a PBKDF2 hash is stored, in `/etc/antirevival/panel-owner.json`; `ANTIREVIVAL_PANEL_OWNER` in both env
files); until then the built-in `kevin` works.

The panels listen only on the VPS itself; reach them through an encrypted SSH tunnel (no public web port, so no HTTPS
certificate is needed):

```powershell
ssh -i $HOME\.ssh\<your key> -N -L 18448:127.0.0.1:18448 -L 18460:127.0.0.1:18460 azureuser@20.217.82.57
```
Then open `http://127.0.0.1:18448/panel/` (FIFA 21) and `http://127.0.0.1:18460/` (FIFA 20). Every
change is made and stored by the VPS. The owner remote panel tools (`tools\legacy\fifa21-host-tools`, `tools\legacy\fifa20-host-tools`,
with the owner key) also work against the VPS once the Azure ports are open.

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

**Update the FIFA 21 server:** build `dotnet publish src/AntiRevival21.UltimateTeam.Server -c Release -r linux-x64 --self-contained -p:PublishSingleFile=true -o out` in `source\fifa21-server-src`, copy `out/AntiRevival21-UltimateTeam-Server` to the VPS, back up, then
`sudo install -m 755 AntiRevival21-UltimateTeam-Server /opt/antirevival/fifa21/bin/ && sudo systemctl restart ar21-server`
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
$env:VpsFifa20Code = '<AR20 account code of the VPS>'   # the accountCode printed by host-prepare on the VPS, with its port changed to 443
$env:VpsFifa20QosPort = '31099'
.\Publish-AntiRevival-Launcher.ps1 -Version 4.0.5 -OutputDirectory 'SEND TO PLAYERS' -PayloadOut $env:TEMPr-payload -ReplaceExisting
```
The codes come from the VPS (they are not stored in Git). Raise `-Version` by one for every update: it is only how
launchers tell they are behind; players never see versions.

**One launcher, updated in place.** `SEND TO PLAYERS\Anti Revival Launcher.exe` is the only launcher; players keep
theirs. Publish an update and every launcher installs it at its next start, downloading only the files that changed
(`SelfUpdate.InstallRuntimeAsync`; files are checked by SHA-256 and kept on the VPS by their hash):
```powershell
py -3.14 deploy\publish_launcher_update.py --version 4.0.5 --payload $env:TEMP\ar-payload --exe 'source\SEND TO PLAYERS\Anti Revival Launcher.exe' --notes "What changed."
gh release upload launcher 'source\SEND TO PLAYERS\Anti Revival Launcher.exe' --repo kevthedev10/project-lime --clobber
```
The exe itself is replaced (and restarted) only when a build raises `RuntimeStore.StubApi`; launchers from before
partial updates (4.0.3) take one whole-exe update first, 4.0.2 shows a Download notice once and the download then
replaces it where it is.

Tests: `dotnet test` in `source\launcher-tests`; `python -m unittest discover -s fifa20-tests` in `source`;
FIFA 21 server: `dotnet test tests/Aurora21.UltimateTeam.Tests` in `source\fifa21-server-src`
(`ULTIMATETEAM_POSTGRES_ROOT` = `source\fifa21-online\postgres`).

## 5. Adding cards (owner)

**Anti Revival Tools → FIFA 21 → Cards:** choose or drop the player's picture. Every background-removal tool (BiRefNet
Portrait, ISNet, U²-Net Human, or "keep as is") cuts the player out, and each shows its cut-out and the card it makes;
pick the best. The picture is framed like the Błaszczykowski card (face size from the face, hair 8 px from the top, head
on the right); drag it on the card and zoom with the wheel or slider to adjust. Pick the design (searchable), the player
and the club (suggestions as you type), position and rating; edit the six ratings or every attribute (the ratings follow
FIFA's formulas). The preview is the card exactly as FIFA 21 draws it. **Add, test and deploy** runs
`database-setup/custom-cards/add_card.py`, builds the server and runs the card tests (removing the card again if they
fail), deploys with `deploy/deploy_fifa21.py` (backup, upload, restart, card and portrait checked) and commits locally.
FIFA asks the server for portraits, so players need no launcher update; restart FIFA 21 to see a new card.

**Card designs** (same app): choose a picture of the card, drag the corners onto its frame, name it, check the preview
with a real card on it, then add (`add_design.py`: art, outline, rarity migration; tests; `deploy_fifa21.py --content`).

**Custom Cards** (same app): every custom card with its picture, the picks and SBCs that hand it out, whether it is on
the server, how many clubs own it, and its files (project and server). **Edit image**: move the current picture or upload a
new one (background-removal tools compared), Save uploads the portrait (old one kept in the tools cache) and every owner
sees it at the next FIFA 21 start. **Disable / Enable**: rules `customCards.disabled` (no pick or pack gives it; owned copies
stay; the Admin Panel can still give it). **Delete**: only a card added here that never reached the server (a card on the
server stays in the catalogue so no club loses a player).

**Icon look** (Cards and Edit image): the green Icon cards' picture treatment (`tools/custom-cards/icon_look.py`, shared with
`make-design-portraits.py`): crest, sponsor and maker's logos removed from the kit below the chin, FIFA's warm darker tone.

**Game tools** (same app, FIFA 21): the tools of Project-21-V2 (`tools/fifa21-game-tools`, listed in its `tools.json`): card
art PNG to DDS (PromoFit v4 without texconv), DDS to PNG previews, DXT encoder self-test, currency artwork, FIFA 21 UI art
export, database miner, client mod (captions, currency text and art), client mod package, promo groups migration, portrait
repair. The FMT tools use `D:\Tools\FrostbiteModdingTool`; none starts the game.

**Accounts / Launcher activity** (same app): every account of both games from every device with its last session, rename
(the club moves with it), delete (detached, restorable), new accounts for every launcher; when launchers were opened and by
which account. Server side: `/usr/local/sbin/antirevival-accounts` (`deploy/linux/antirevival-accounts.py`; it backs up
first).

**By hand:** `py -3.14 source/fifa21-server-src/database-setup/custom-cards/add_card.py --base <player id> --design 100
--rating 93 --image player.png`, then `py -3.14 deploy/deploy_fifa21.py --heads p<card id> --card <card id>`.

**Portraits:** every custom portrait is framed like FUT Birthday Reus (pifa21's Błaszczykowski fix): face 58 px wide, top
at y 17.5, centre x 139.5, EA's bottom and corner fades (`tools/promo-portrait/reframe_heads.py`). The
`custom-playerheads` folder is not in Git (player photos); `deploy_fifa21.py --heads all` uploads it.
