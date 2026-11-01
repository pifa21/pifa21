# FIFA 20 Online — Host / Guest over ZeroTier or a Relay

The Anti Revival Launcher's **FIFA 20 Online** page lets one player host the FIFA 20 community backend on their
own Windows PC, and friends join it from their PCs. The PCs can reach each other over **ZeroTier**, the same
LAN, direct router forwarding, or an optional public relay.

> **Status:** host/guest connection checks and the FIFA 20 launch/observation flow are implemented. The historical
> tests below do not verify a current two-PC match; that still requires a second player and live game test.

## What runs where

```
HOST PC                                                  GUEST PC
anti_revival_fifa20.py host-serve                        anti_revival_fifa20.py guest-join
  └ localfut20/server.py (upstream, unchanged)             └ runtime-source/odyssey_bridge.py (upstream, unchanged)
      bridge  TLS  <ZeroTier IP>:44322  ◄──── pinned TLS ────  127.0.0.1: 42230 44321 443 8085 17502 42232
      QoS     UDP  0.0.0.0:17502       ◄──── DirtySDK QoS ───  (what FIFA 20 would use)
      relay   UDP  <ZeroTier IP>:31000-31199 (per match)
      Blaze 127.0.0.1:45321 · FUT 127.0.0.1:48085 · EASW 127.0.0.1:52232 · QoS HTTP :27502   (reached only through the bridge)
```

* ZeroTier, LAN, router forwarding, and the optional public relay provide network paths. Sign-in, clubs and matchmaking come from the Host's backend.
* The backend's own listeners are moved off the standard ports (`advertised_*` ports in the upstream server),
  so the Host can also run a guest bridge on the same PC.
* Every endpoint the backend advertises (`public_host`, `public_ip`, `gameplay_relay_public_ip`) is the address the
  Host chose, so it is the one the Guest can reach. Each guest's relay address is the IP they dialed.

## Authentication

* **Guest passes:** for each friend the Host creates a pass (Host card → *Guest passes*). It is a normal
  community account on the Host's backend (PBKDF2 password, upstream `login` bridge operation), with its own
  club. The **join code** contains the host address, its certificate pin and the pass:
  `AR20:<host IP>:44322:<pin>:<pass>:<secret>`. Send it privately; *Revoke* disables it and ends its sessions.
* The bridge certificate is generated on the Host (`%LOCALAPPDATA%\Project21\FIFA20Online\host\certs`).
  The private key never leaves that PC; the pin in the code makes Guests refuse any other server.
* Not used: Discord tokens, `selftest:` identities (`ODYSSEY_SELFTEST_IDENTITIES` is stripped from the
  environment), Origin/LSX login emulation, or any EA account. This is community authorization only.

## Setup — host and guests

1. Install ZeroTier One (<https://www.zerotier.com/download/>). The Host creates a private network in
   ZeroTier Central; both PCs join its Network ID; the Host authorizes both PCs in ZeroTier Central.
   (Friends on the same LAN can skip ZeroTier and use the LAN address. Guests outside that network can use the
   optional public relay described below.)
2. Run `Anti Revival Launcher.exe` and open **FIFA 20 Online**. The *Network* strip shows
   "ZeroTier connected" and this PC's ZeroTier IP.

### Host PC
1. Pick the ZeroTier address under *Host address* → **Start hosting**. The rows show which services passed
   their own protocol check (pinned TLS health, Blaze, FUT HTTP, EASW, QoS HTTP, QoS UDP, relay range).
2. **Allow guests (admin)** — after a confirmation dialog, Windows asks for approval and three inbound rules are
   added, limited to the host address and its ZeroTier subnet: TCP 44322, UDP 17502, UDP 31000–31199.
   **Remove rules** deletes them.
3. Enter a friend's player name → **Create pass** → **Copy code** → send it privately.
4. **Stop hosting** (or closing the launcher, after a confirmation) stops the backend. A Windows job object
   also kills it if the launcher crashes.

### Guest PC
1. Paste the join code (or pick a *Saved host*). Typing only an IP lets you **Check host**, but not join.
2. **Check host** → pinned TLS + backend health + QoS UDP reply. **Join host** → signs in with the pass, starts
   the local bridge, then proves the session with a FUT HTTP request, the club data and a Blaze Fire2 ping through
   the tunnel. Only then the state becomes **Connected**.
3. **Save host** remembers it (the pass is encrypted with Windows DPAPI for your account). **Leave** stops the bridge.

## Troubleshooting

| Symptom | Fix |
| --- | --- |
| "ZeroTier not installed / service stopped / No ZeroTier network" | Install/start ZeroTier, join the Network ID, get authorized in ZeroTier Central. |
| Guest: *Host bridge* `TimeoutError` / `ConnectionRefused` | Host not hosting, wrong IP, or firewall rules missing on the Host (**Allow guests**). Both PCs must show the same ZeroTier network. |
| Guest: certificate does not match the pin | The Host regenerated its certificate or the code is old/edited — ask for a new code. |
| Guest: QoS UDP no reply | Host firewall UDP 17502, or a ZeroTier flow rule blocks UDP. |
| Join refused: invalid credentials | The pass was revoked or mistyped; ask the Host for a new one. |
| Local ports in use (42230, 44321, 443, 8085, 17502, 42232) | Stop FIFA 21 Local services or other FIFA launchers on the Guest PC. |
| TCP 44322 already in use on Host | Another host (or launcher) is running; stop it. |
| Windows "allow access" prompt for python.exe was declined | That creates a block rule that overrides ours: remove it in *Windows Defender Firewall → Inbound rules*. |

Logs: `%LOCALAPPDATA%\Project21\FIFA20Online\logs\` (`fifa20-online.log`, `host-server.log`, `guest-bridge.log`);
backend state in `...\FIFA20Online\host\runtime`.

## FIFA 20 game connection status

The current launcher's **Host & Play** and **Join & Play** paths start the online client bridge, configure local routing, launch FIFA20.exe, run the bundled client trust step in memory, and wait for the game to reach Blaze. A backend sign-in or a green relay check by itself does not prove the game connected; the launcher reports success only after it observes the game's Blaze connection.

The older test record below predates that observed game-launch flow. Its offline game launch and same-PC bridge check do **not** verify that two players can enter a match. A current FIFA 20 game connection and a match between separate PCs remain unverified until tested with a second player.

## Public relay fallback

The FIFA 20 launcher includes a host-side relay client and advertises the relay address alongside a LAN or ZeroTier address after the relay accepts the host. The service must be deployed separately on a public IPv4 machine; the player updater contains no relay-host folder or shared endpoint. Allow TCP 44322 and 44330 plus UDP 44331, 17502, and 31000–31019 in the machine and provider firewalls. The host enters the public relay address and private token under **Host → Relay**. Test from a second internet connection before relying on it. When no public relay is provisioned, both players can use the launcher's ZeroTier network mode if they have joined and been authorized on the same network.

## Test evidence (2026-10-14, one PC: ZeroTier `f3797ba7a8866cc8`, 10.43.222.187)

| # | Test | Result |
| --- | --- | --- |
| 1 | Published EXE starts, payload extracts and verifies, no bootstrap error (`--smoke-test`, exit 0) | PASS |
| 2 | Buttons: Start/Stop hosting, Re-check, Allow guests (UAC), Create pass, Check host, Join host, Copy, Browse | PASS for those exercised in the real UI (see report); Leave/Revoke/Remove rules/Forget/Play offline exercised in code review only — NOT clicked |
| 3 | Host starts backend; all 7 checks OK (pinned TLS health, Blaze, FUT, EASW, QoS HTTP, QoS UDP, relay range); wrong pin refused | PASS |
| 4 | Guest validates address, pinned TLS + QoS UDP, signs in with a pass, FUT `/localfut/v1/me` persona, club data, Blaze Fire2 ping through the bridge | PASS (guest and host on the same PC over its ZeroTier IP) |
| 5 | Two separate PCs communicate over ZeroTier | **NOT VERIFIED** (no second PC) |
| 6 | Guest joins the Host's session through the current FIFA 20 game flow | **NOT VERIFIED** (historical run used offline launch) |
| 7 | Two players enter a FIFA 20 match | **NOT VERIFIED** (requires a second PC and a live match) |
| 8 | FIFA 21 Local and other existing functions | Code unchanged; FIFA 21 flow not exercised in this pass |
| 9 | Clean Windows install | **NOT VERIFIED** — self-contained .NET and bundled Python; requires Windows 10/11 x64, PowerShell 5.1 (built in), and ZeroTier One for internet play |
