# Self-hosting PIFA 21: launch signer and launcher

The hosted server only lets a player in after it verifies a short-lived, signed launch assertion
(`LaunchAssertionVerifier`, [the launcher contract](../pifa15-launcher-handoff.md)). Upstream that assertion comes from
the PIFA account service and the shared PIFA launcher, which is hardwired to `21.pifafut.com`. Neither is in this
repository. This folder replaces both for a self-hosted server:

| Piece | What it is |
| --- | --- |
| `Pifa21.SelfHost.Signer` (`pifa21-signer`) | A small account service. Players prove who they are with a personal key from the operator, or by signing in with Discord. `POST /signer/v1/launch-proof` then returns a fresh ES256 assertion (`aud=pifa21-launch`, `sub`=the player's id, 60 s, random `jti`). Only hashes of keys and sessions are stored. Runs as the `signer` compose service. |
| `Pifa21.SelfHost.Client` | The launch flow shared by both launchers: health gate, install manifest and zip (size + SHA-256, no path escapes), trust anchors (no private keys), proof, `POST /client/launch`, the pack's `runtime.json` command with the code on stdin, cleanup when FIFA exits, and the Discord sign-in. |
| `Pifa21.SelfHost.Gui` (`PIFA21Play.exe`) | The Windows launcher window: server, game, Discord sign-in or key, live server status, Check / Play / Clean up and a log. |
| `Pifa21.SelfHost.Launcher` (`pifa21-play.exe`) | The same flow as a console program (`setup`, `login`, `status`, `check`, `play`, `cleanup`); the Linux wrapper uses it. |
| `linux/pifa21-play.sh` | **Experimental.** Runs the launcher inside FIFA's Wine/Proton prefix and manages `/etc/hosts`. See [linux/README.md](linux/README.md). |

The server, its identity rules and the client pack are unchanged. The only pack change is that
`Start-PIFA21.ps1` accepts `PIFA21_MATH_REPORT_HOSTS`, so the maths bridge reports to *your* server, not upstream's.

## Status (2026-10-28)

| Check | Result |
| --- | --- |
| Signer assertions against the server's real `LaunchAssertionVerifier` (accept once, replay, wrong key/issuer, expiry, one-line key format) | Passed (`dotnet test`) |
| Launcher handshake against the server's real `ClientApiEndpoint` in-process (health, pack, anchors, proof, code bound to the player) | Passed (`dotnet test`) |
| Docker: `server`, `redirector`, `db`, `backup`, `signer` from `deploy/compose.yaml` on Linux; FUT 401 without a session, redirector `<secure>1</secure>`, `/client/health` 200, signer health 200 | Passed (sandbox Docker) |
| `pifa21-play check` against that stack, both natively and under Wine 9.0 | Passed: pack installed, proof issued, launch code issued |
| Discord sign-in: the real signer and the real launcher sign-in, with a stand-in Discord API and browser (listed/any modes, unlisted account, denied consent, PKCE, one-time codes, session expiry, remove-player ends sessions) | Passed (`dotnet test`) |
| Signer container with Discord on: health reports `discord: true`, `/discord/start` redirects to Discord's authorize page | Passed (sandbox Docker) |
| GUI under Wine 9.0 against that stack (screenshots): status shows the server open; Check passes; "Sign in with Discord" opens the browser, and a failed Discord exchange comes back as a clear message | Passed. A real Discord application was not used |
| A real FIFA 21 launch on Windows: GUI, Azure VM running `deploy/compose.yaml` with the signer, EA App copy | **Passed (player report, 2026-10-28):** Check passed, FIFA started, and the new-club flow completed without errors. See [the hosting evidence](../native-hosting-investigation.md#self-host-launch-2026-10-28) |
| A real FIFA 21 launch on Linux | **Not run** |
| Windows `play` path (elevation, `Start-PIFA21.ps1`) | GUI: passed in the launch above. Console `pifa21-play`: **not run**. Cleanup after FIFA exits: not reported |
| GUI on real Windows | Passed (the launch above) |
| Player list page: every action and the guards (public port 404, other Host, cross-site, other Origin, form posts) over real HTTP | Passed (`dotnet test`) |
| Player list page in Chromium (light, dark, phone width): add with key and the one-time key dialog, rename, no console errors, no horizontal scroll | Passed (screenshots) |
| Two players on different networks, both launching on Windows with their own keys (CI-deployed VM, 2026-10-28/29) | **Passed:** a second player's first launch and new club; an online Friendlies match paired and played in full through the relay (0 drops, about 35 ms, ≤0.07% loss), with both results reported. See [the evening test](../native-hosting-investigation.md#hosted-evening-test-2026-10-2829) |

Two players have reached FUT through it and played an online Friendlies match. A Division Rivals, Draft or Champions
match between two players, and Discord sign-in, are still untested.

## Operator: server side

Use the deployment guide in [../deploy/README.md](../deploy/README.md) first. Then, in the deploy folder (or follow
[vps-setup.md](vps-setup.md), every step for a fresh Ubuntu VPS and domain in order):

1. In `.env`:
   - add `signer` to `COMPOSE_PROFILES` (for example `launcher,signer`);
   - set `LAUNCH_ISSUER=https://<LAUNCHER_DOMAIN>/signer`;
   - leave `LAUNCH_HS256_SECRET` empty.
2. Build the signer and make its key once. Keep the printed line: it is the public half.
   ```sh
   docker compose build signer
   docker compose run --rm --no-deps signer generate-key
   ```
   Put the printed line in `.env` as `LAUNCH_ES256_PUBLIC_KEY=...`. The private key stays in the `signer-data` volume.
   `generate-key` refuses to replace an existing key. Back up that volume: a new key locks everyone out until the
   server's public key changes to match it.
3. Add each player, on the player list page below or with the commands. The key is shown once; send it privately.
   ```sh
   docker compose run --rm --no-deps signer add-player --discord-id 123456789012345678 --name Alice
   docker compose run --rm --no-deps signer list-players
   docker compose run --rm --no-deps signer remove-player --discord-id 123456789012345678
   ```
   The id must be 5-32 digits because the server's contract calls it a Discord id. Use the player's real Discord id if
   you plan to use Discord role checks later; otherwise any unique number works. The id derives the persona and club
   (`PlayerIdentity`), so don't reuse one for a different person. The signer re-reads `players.json` when it changes, so
   no restart is needed.
4. `docker compose up -d`. Caddy publishes `/signer/*` beside `/client/*` (both on `LAUNCHER_DOMAIN`).
5. **Open the server.** A fresh database starts in maintenance, and migration 103 seeds the *upstream* PIFA Discord's
   Founder/Co-Founder/Developer role ids as the only play and bypass roles. With no Discord bot, every launch is then
   refused (the server logs `play roles are set but the Discord bot token or server id is missing`). Clear both through
   the private panel (an SSH tunnel to `127.0.0.1:18448`, Access & maintenance), or from the server itself:
   ```sh
   curl -s -X POST -H 'Content-Type: application/json' \
     -d '{"maintenance":false,"playRoles":"","bypassRoles":""}' \
     http://127.0.0.1:18448/panel/api/maintenance/blaze-access
   ```
   With no play roles, every player the signer knows may launch. The player list *is* the access list.

### The player list page

The signer serves a small admin page on the server's loopback only (`127.0.0.1:18450`, `SIGNER_ADMIN_LISTEN`), the same
way the server's panel is private. Open it through an SSH tunnel:

```sh
ssh -N -L 18450:127.0.0.1:18450 you@your-server
# then browse to http://127.0.0.1:18450/admin/
```

From there you can add a player (with a key, shown once with a Copy button, or Discord sign-in only), rename them (the
name their club takes), issue a new key when one is lost or leaked (the old one stops working at once), sign them out of
every Discord-signed-in launcher, or remove them. In Discord `any` mode it also lists accounts that signed in without
being added, with "Add to list". It is the same `players.json` as the `add-player` commands, which keep working.

There is no password: reaching the port is the credential, so keep it off the internet (Caddy never forwards it, and
host networking binds it to 127.0.0.1). The page refuses requests from other sites in your browser, a Host other than
`127.0.0.1`/`localhost` (DNS rebinding), and anything but JSON for changes, and it cannot be framed. Set
`SIGNER_ADMIN_LISTEN=off` to turn it off. Only a browser on the server itself can skip the tunnel; on Unraid or a VPS,
use the tunnel (on Unraid, enable SSH under Settings → Management Access).

### Optional: Discord sign-in

Instead of handing out keys, players can sign in with Discord (`Sign in with Discord` in the GUI, `pifa21-play login`):

1. At <https://discord.com/developers/applications> create an application. Under OAuth2, add the redirect
   `https://<LAUNCHER_DOMAIN>/signer/v1/discord/callback`. Only the `identify` scope is used; no bot is needed for this.
2. In `.env`, set `SIGNER_DISCORD_CLIENT_ID` and `SIGNER_DISCORD_CLIENT_SECRET` from that page, and
   `SIGNER_PUBLIC_URL=https://<LAUNCHER_DOMAIN>/signer`. Then `docker compose up -d signer`. The signer log names the
   redirect it expects.
3. Choose who may sign in with `SIGNER_DISCORD_ACCESS`:
   - `listed` (default): only Discord ids you added. Add players without a key:
     `docker compose run --rm --no-deps signer add-player --discord-id <their Discord id> --no-key`.
   - `any`: any Discord account gets a session, so the server's panel must decide who plays. Set
     `DISCORD_BOT_TOKEN`, then the Discord server id and play roles in the panel. **With no play roles, `any` lets
     everyone with a Discord account onto your server.**

A sign-in gives the launcher a session for `SIGNER_SESSION_DAYS` (default 30), at most five per account.
`remove-player` ends that player's sessions; in `listed` mode a session also stops working once the id leaves
`players.json`. The Discord token is used once to read the account id and is never stored.

Optional: `LAUNCHER_ALIASES` in `.env` adds backup hostnames to Caddy (space-separated, DNS you control). The upstream
Caddyfile hardcoded two upstream names; they are now empty by default.

## Player: Windows

Build once (the .NET 10 SDK, from `ultimateteam/selfhost/`; Linux or Windows):

```powershell
dotnet publish Pifa21.SelfHost.Gui -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:PifaDefaultServer=https://play.example.com -o publish
dotnet publish Pifa21.SelfHost.Launcher -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:PifaDefaultServer=https://play.example.com -o publish
```

`-p:PifaDefaultServer` builds your server into the launcher, so players never type it. Leave it out and the launcher
asks for the address. A saved server in `launcher.json` always wins over the built-in one.

**The window** (`PIFA21Play.exe`, about 115 MB as it carries .NET; Windows asks for administrator rights when it opens,
like the shared launcher) is made for players who are not technical. One big button always shows the next step:

1. **Enter server address**, only when none was built in.
2. **Find FIFA 21**, only when it was not found automatically. The launcher looks in Windows' uninstall entries (the
   EA app, Origin and Steam write one), Steam's libraries and the default folders.
3. **Enter invite key** (the key from `add-player` or the player list page), or **Sign in with Discord** when the
   signer has Discord on.
4. **Play**: it starts FIFA and cleans up when FIFA closes.

Above the button, the server's status is shown in plain words and rechecked every 30 seconds. Failures become a short
sentence; the full log is behind **Show details**, with **Copy details** for sending it to the operator. If a game did
not reach its cleanup (the PC restarted, or the launcher was ended), the next start tidies up first. **Repair** runs
the same cleanup by hand. Closing the window while FIFA runs asks first, then still cleans up.

[PLAYER-GUIDE.md](PLAYER-GUIDE.md) is a short guide to send to players.

**The console** (`pifa21-play.exe`), the same steps:

```powershell
.\pifa21-play.exe setup --server https://play.example.com --game "D:\Games\FIFA 21\FIFA21.exe"
.\pifa21-play.exe login          # Discord, or: setup --key a21_...
.\pifa21-play.exe check          # the whole handshake without starting FIFA
.\pifa21-play.exe play
```

Both share their settings, so a sign-in in one is used by the other.

Settings live in `%LOCALAPPDATA%\PIFA21\SelfHost\launcher.json` (`PIFA21_SELFHOST_HOME` moves them). The client
pack installs beside them as `runtime-<version>`, and logs go to `logs\fifa21`. `PIFA21_PLAYER_KEY` overrides the
saved key. `cleanup` removes the hosts entry if a run was interrupted.

The pack starts FIFA itself: through the EA app for an EA app copy, through Steam for a Steam copy, otherwise
directly and suspended (see the header of `client-pack/Start-PIFA21.ps1`).

## Not done yet

- A launch on Linux. A two-player Division Rivals, Draft or Champions match; an online Friendlies match between two
  networks passed on 2026-10-29. QoS probes and maths groups were not seen in that match.
- A real Discord application has not been used against the signer (the tests use a stand-in Discord API).
- The GUI has no installer, code signature or auto-update: Windows SmartScreen warns about it on first start, and a
  new launcher must be downloaded again (a new client pack still installs itself). The one-button window has been
  rendered off-screen and its launch flow is unchanged, but it has not yet been used for a real launch.
- CI builds and deploys the signer image beside the server's (see [vps-setup.md](vps-setup.md#automatic-deploys-from-main));
  an automatic deploy to a real VPS has not run yet.

**Next concrete test:** two players on different networks search Division Rivals at the same time and play a full
match; then both check their rewards and Rivals progress, and the second player reconnects later. Keep both players'
`logs\fifa21` and the server log if it fails.
