ANTI REVIVAL LAUNCHER
FIFA 21 LOCAL FUT + FIFA 20 COMMUNITY BETA

The launcher keeps legacy filenames and user-data locations internally for
upgrade compatibility; these do not change the name shown in the application.
==============================

The graphical launcher starts the bundled local FIFA 21 FUT/Blaze services
on this PC. The services do not require a VPS, Docker, WireGuard, Discord, or
a remote backend. Local operation does not provide access to remote
EA services.

BUILD AND PUBLISH
-----------------
Build the WPF launcher with the included build script in the project root.
Create a portable, self-contained Windows x64 release with the included
publish script in the project root.

The distributable is SEND TO PLAYERS\Anti Revival Launcher.exe. It is a
self-contained single-file release: the launcher extracts its embedded local
runtime under the current Windows user's AppData on first run. It does not
require the build tools or .NET runtime to be installed on the recipient PC.

REQUIREMENTS AND FIRST RUN
--------------------------
- Windows 10/11, 64-bit.
- Windows PowerShell 5.1, included with Windows, is used internally for the
  service bootstrap and cleanup. No terminal interaction is required.
- The launcher and Python service runtime are self-contained; no separate
  .NET or Python installation is needed.
- Your own legally obtained FIFA 21 installation. Game binaries are not
  included. Common EA App, Origin, and Steam locations are detected; choose
  FIFA21.exe in Settings only if the game is installed elsewhere.
- Depending on the installation and launch mode, the game may also require
  EA App and a valid EA account/license.
- Starting local services alone does not require administrator approval.
- Playing the game requires Windows administrator approval for protected
  hosts-file routing and the existing in-memory game trust/auth bridge.
  Declining UAC prevents those operations; the launcher does not bypass the
  prompt.

On first local service startup, the bundled Python runtime creates a unique
local certificate and private key set under runtime-source\certs. The private
keys are intentionally excluded from the release. Keep generated keys private
and do not distribute them. Existing game-authentication and integrity flows
remain; Discord authentication has been removed from the launcher.

USER DATA
---------
Launcher settings, logs, and bootstrap state: legacy per-user Anti Revival data folder
Local club data:             %LOCALAPPDATA%\FIFA21LocalFUT

STOPPING SERVICES
-----------------
Use Stop in the graphical launcher to shut down the local services cleanly.

FIFA 20 ONLINE (HOST / GUEST, NO VPS)
-------------------------------------
The FIFA 20 Online page runs the bundled FIFA 20 community backend on the
Host's own PC and lets friends join over ZeroTier (or the same LAN):
- Host: pick the ZeroTier address, Start hosting (each service is checked),
  Allow guests (adds three scoped firewall rules after Windows approval),
  then Create pass for each friend and send them the join code privately.
- Guest: paste the join code, Check host, Join host. Connected is shown only
  after the session, club and Blaze connection work through the bridge.
- Launching FIFA 20 into online play is BLOCKED: the game only trusts the
  backend after an in-memory trust patch, which this launcher does not ship
  or run. "Play FIFA 20 (offline)" starts the game as installed.
Full setup for both PCs, troubleshooting, limits and test results:
FIFA20-ONLINE-ZEROTIER.md

BUILD NOTE: run Publish-Project21-Launcher.ps1 with PowerShell 7 (pwsh); the
release is SEND TO PLAYERS\Anti Revival Launcher.exe and also embeds the
fifa20-online backend (no keys, patches or memory guards are packaged).