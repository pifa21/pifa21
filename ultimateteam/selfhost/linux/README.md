# PIFA 21 on Linux (Wine / Proton): research and experimental path

FIFA 21 is a Windows game. On Linux it runs under Wine or Proton (ProtonDB: Silver from 33 reports, trending Gold,
best report Platinum, read 2026-10-27). The client pack assumes Windows: `Start-PIFA21.ps1` runs elevated in
Windows PowerShell, edits `C:\Windows\System32\drivers\etc\hosts`, and runs three Windows helpers against FIFA's
process. This page records what carries over, what was measured, and what is still unknown.

## How the Linux path works

Windows PowerShell 5.1 does not run under Wine, so `runtime.json` cannot be run as is. Instead,
`pifa21-play.exe play --wine` (`WineLaunch.cs`) does the pack's **direct** launch itself, inside FIFA's prefix, with
the pack's own helpers in the script's order:

1. Start `FIFA21.exe` suspended (`CreateProcessW`, `CREATE_SUSPENDED`).
2. Start the maths bridge (`PIFA21-MathBridge.exe`). This step is best-effort.
3. Run the trust patch (`trust\PIFA21-UltimateTeam-Server.exe trust-patch`, with the Origin bootstrap bypass), then resume FIFA.
4. Hand the launch code to the auth bridge (`PIFA21-LocalAuthBridge.exe --hosted`) on stdin.
5. Print `[ROUTE] <ip>`. The Linux wrapper (`pifa21-play.sh`) then writes the `spring18.gosredirector.ea.com` lines to
   `/etc/hosts`, and removes them on `[UNROUTE]`, exit or Ctrl+C.

Only a direct copy (no EA app, not Steam) is supported in this mode, which is also what the upstream README
recommends. The script's `anadius.cfg` username sync is not ported.

## Evidence (sandbox, Wine 9.0 / Ubuntu 24.04, 2026-10-27)

Each result is marked **observed** (run here) or **inferred**. No FIFA 21 binary was available, so nothing below proves
that FIFA itself reaches the hub under Wine.

| Question | Result |
| --- | --- |
| Does the launcher exe run under Wine? | **Observed:** yes, once published with `IncludeAllContentForSelfExtract`. The plain single-file bundle fails with `Incorrect alignment (0x8007046C)` loading `System.Private.CoreLib`, so the project now sets that property. |
| Can it detect Wine? | **Observed:** yes (`ntdll!wine_get_version`); `check` reports "running under Wine". |
| Full handshake from inside Wine to the Docker stack (health, pack, trust anchors, proof, launch code) | **Observed:** passed. |
| Does the pack's trust-patch exe run under Wine? | **Observed:** yes. |
| Can it open and scan a *suspended* Wine process? | **Observed:** yes. A stand-in `FIFA21.exe` (Wine's `ping.exe`, renamed) was started suspended, then found, opened and scanned; it reported 0 copies, as expected for a non-FIFA binary. The launcher then terminated the stand-in and left no process behind. Whether FIFA's real tables are found and patched is **unconfirmed**. |
| Auth bridge and maths bridge (.NET Framework) | **Observed:** both start once wine-mono is installed (Proton bundles it; plain Wine needs it). The auth bridge's self-test fails on `SetProcessInformation(ProcessPowerThrottling)` (Windows error 1). In a real launch that call only logs a `[WARN]` (`FIFA21-LocalAuthBridge.cs`, `KeepFullSpeed`). Its in-memory install into FIFA is **unconfirmed** under Wine. |
| Does Wine resolve names through `/etc/hosts`? | **Observed:** yes. `wine ping spring18.gosredirector.ea.com` resolved to EA's address, then to the test address once `/etc/hosts` named it. The prefix's own `drivers\etc\hosts` is not what the wrapper edits. |
| Wrapper hosts handling | **Observed** with a stand-in runner: the entry is added on `[ROUTE]` and removed on `[UNROUTE]`, on failure and on exit. It refuses if another line already names the host, and passes the launcher's exit code through. Shellcheck is clean. |

## The maths problem (the real risk)

FIFA 21 takes its maths (`acosf`, `atan2f`, `pow`, ...) from `ucrtbase.dll`. Two clients with different maths desync
online. That is why the pack has a maths bridge and the server pairs players by maths group (`MathGroups`). Wine
ships its own `ucrtbase`, and CodeWeavers' Rémi Bernon has written that Wine's maths functions differ from Windows'
enough to upset games. Wine bug reports for other games (Serious Sam, Touhou) describe exactly this kind of
cross-platform desync.

- **Observed:** by default, the maths bridge self-test under Wine fails with "The bundled copy did not load as a
  separate module". Wine hands back its built-in `ucrtbase` even for a full-path load.
- **Observed:** with `WINEDLLOVERRIDES="ucrtbase=n,b"` the self-test passes. The pinned Microsoft
  `ucrtbase.dll` 10.0.26100.1742 loads, all 50 imports resolve, and the helper measured that **Wine's own `acosf`
  differs from it on 452 of 200,000 inputs**.
- `pifa21-play.sh` therefore adds `ucrtbase=n,b` to `WINEDLLOVERRIDES` (set `PIFA21_NATIVE_UCRT=0` to stop it).
  **Inferred, not observed:** FIFA's own imports still bind Wine's built-in DLL from `system32` at startup, and the
  bridge then switches them to the pinned copy, as on Windows. If the bridge fails, the player's group is unknown (the
  Wine path sends no `X-PIFA21-Windows` build) and the server will pair them with anyone, so expect desyncs.

## Setting it up (experimental)

1. Get FIFA 21 running under Wine or Proton first, offline, without PIFA. Note its prefix (`WINEPREFIX`, or
   `.../steamapps/compatdata/<id>/pfx` for a non-Steam game added to Steam) and the Proton build it uses.
2. Use a direct copy. The EA app under Proton is fragile, and this mode refuses EA app and Steam installs.
3. Proton bundles wine-mono. For plain Wine, install wine-mono into the prefix (the helpers are .NET Framework).
4. Build `pifa21-play.exe` (see [../README.md](../README.md)) and put it beside `pifa21-play.sh`.
5. Run in the same prefix as FIFA:
   ```sh
   export WINEPREFIX=~/Games/fifa21/pfx           # FIFA's prefix
   export PIFA21_RUNNER=wine                    # or: umu-run (with GAMEID/PROTONPATH as you start FIFA)
   ./pifa21-play.sh setup --server https://play.example.com --key a21_... --game 'Z:\home\me\Games\FIFA 21\FIFA21.exe'
   ./pifa21-play.sh check
   ./pifa21-play.sh play                        # asks for sudo once, for /etc/hosts
   ```
   Do not start FIFA yourself. The launcher must start it, so that FIFA and the helpers share one wineserver.

## Open questions, in the order to test them

1. Does FIFA 21 start from `CreateProcess(CREATE_SUSPENDED)` under the player's Proton, and does the trust patch find
   its GOS 2015 table? (`logs/fifa21/trust-patch.log` in the prefix's `AppData\Local\PIFA21\SelfHost`.)
2. Does the auth bridge's in-memory install succeed? (`auth-bridge.log`.) Old Wine reports describe flaky remote-thread
   injection (a comment on Wine bug 13915; bug 47503, still UNCONFIRMED since 2019).
3. Does the maths bridge report `[READY]` and `[REPORTED]` with `ucrtbase=n,b` against real FIFA, and does FIFA still
   run with it? (`math-bridge.log`.)
4. A Linux vs Windows online match: does it desync?
5. Anti-cheat: FIFA 21 is not known to ship kernel anti-cheat (EA's arrived with later titles), but this is
   unverified.

## Sources

- [ProtonDB summary API for FIFA 21 (app 1313860)](https://www.protondb.com/api/v1/reports/summaries/1313860.json)
- [Proton issue #4234: EA SPORTS FIFA 21](https://github.com/ValveSoftware/Proton/issues/4234)
- [CodeWeavers, "ucrtcringe.dll: reverse engineering ucrtbase.dll" (Rémi Bernon)](https://www.codeweavers.com/blog/rbernon/2022/9/12/ucrtcringedll-reverse-engineering-ucrtbasedll-for-pain-and-non-profit)
- [Wine bug 50429: Serious Sam multiplayer desync with Wine's maths](https://list.winehq.org/hyperkitty/list/wine-bugs@list.winehq.org/thread/BO6HWZS7WPLGVLYHVCJJ3EC76AEQP6WL/)
- [Wine bug 55039: Touhou 12.3 online desync](https://list.winehq.org/hyperkitty/list/wine-bugs@list.winehq.org/thread/LC6AXMAFFJZL6GGLOHBW5PZ7CMRCEGRZ/)
- [Wine bug 47503: CREATE_SUSPENDED + ResumeThread problems (unconfirmed, 2019)](https://bugs.winehq.org/show_bug.cgi?id=47503)
- [WineHQ forum: DLL load order, builtin vs native](https://forum.winehq.org/viewtopic.php?p=1105)
