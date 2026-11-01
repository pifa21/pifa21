# Anti Revival Launcher — Player Guide (version 3.1.13)

This guide explains everything about the Anti Revival Launcher in plain language. You do not need to be a computer expert. Read the parts you need; each one stands on its own.

**Quick start (2 minutes)**

1. Put `Anti Revival Launcher.exe` in a folder you like (for example `D:\Anti Revival`).
2. Double-click it. The first start takes about 10–30 seconds while it unpacks itself.
3. Pick **FIFA 20** or **FIFA 21**.
4. One friend presses **Host & Play** and sends the code it shows. Everyone else pastes that code and presses **Join & Play**.

---

## Contents

1. [Launcher Overview](#1-launcher-overview)
2. [Settings Explained](#2-settings-explained)
3. [Installation and Setup](#3-installation-and-setup)
4. [How to Host a Game](#4-how-to-host-a-game)
5. [Host Configuration and Code](#5-host-configuration-and-code)
6. [How to Join a Game](#6-how-to-join-a-game)
7. [Network and Port Configuration](#7-network-and-port-configuration)
8. [Troubleshooting](#8-troubleshooting)
9. [Auto-Update System](#9-auto-update-system)
10. [Match History and Statistics](#10-match-history-and-statistics)
11. [File Structure and Configuration](#11-file-structure-and-configuration)
12. [Frequently Asked Questions](#12-frequently-asked-questions)

---

## 1. Launcher Overview

The Anti Revival Launcher lets you and your friends play **FIFA 20** and **FIFA 21 Ultimate Team online with each other**, without EA's servers. One player's PC becomes the **host**: it runs the game services, keeps everyone's clubs and saves all progress. The other players are **guests**: they connect to the host.

### What it does for you

| Feature | What it means |
|---|---|
| **Host & Play** | Starts the game services on your PC, prepares Windows and your router, starts the game, and gives you a code to send to friends. |
| **Join & Play** | Takes the host's code, checks the connection to the host, prepares your PC and starts the game connected to the host. |
| **Accounts** | Each player picks an account name (for example `kevin`, `regeed`, `kxyn`). Every account has **one main club**, the same whether you host or join (FIFA 21, from 3.0.2; see [section 10](#your-club-on-every-host-fifa-21)). |
| **FIFA 20 and FIFA 21** | Both games are supported. Each has its own settings, codes and data. |
| **LAN and ZeroTier** | Play on the same home network (LAN), or over the internet with ZeroTier (a private virtual LAN). FIFA 20 can also use the optional public relay bundle when guests are outside the host's LAN or ZeroTier network. |
| **Overview** | Match history, results, head-to-head records, Rivals vs FUT Champions, top scorers and statistics. |
| **Settings** | Launch via Steam, Diagnose and fix, individual repair tools, Close Game & Background Tasks, Check for Updates. |
| **Safe stopping** | **Stop & Restore** undoes everything the launcher changed for the session (hosts file entries, router port forwards). |
| **Updates without re-downloading** | New versions come as a small **updater** file that only adds the files that changed. Your clubs are never touched. |

### The three pages (left menu)

- **Play**:
  - A banner shows the selected game, **FIFA 21** or **FIFA 20**. Switch between them at the top right. Each game has its own server, join codes and clubs.
  - Choose Host & Play or Join & Play, and the connection (LAN or ZeroTier).
  - The session panel shows every step the launcher checked, with OK / WARNING / FAILED.
- **Overview**: your FIFA 21 profile, last five results, win rate, results by competition, head-to-head, top scorers and match history.
- **Settings**: game files and Steam, repair tools, the Admin Panel and updates.

The version you run is shown at the top left, under **ANTI REVIVAL ONLINE** (for example `v3.0.33`). The bottom-left box shows whether a session is running. The look was redesigned in 3.0.3; every button works as before.

---

## 2. Settings Explained

Open **Settings** in the left menu.

### Game files

Shows where `FIFA20.exe` and `FIFA21.exe` are. The launcher finds them automatically when it can. If it shows "not found", press **BROWSE…** and choose the game's `.exe` file (for example `D:\GAMES\FIFA 21\FIFA21.exe`). You only need the game you actually play.

### Launch via Steam

- **On:** the launcher starts the game **through Steam** (Steam overlay, controller settings, playtime tracking).
  - **FIFA 21:** if you own FIFA 21 on Steam, the launcher uses Steam's own FIFA 21. Otherwise, add `FIFA21.exe` to Steam as a **Non-Steam Game** (Steam → *Games* → *Add a Non-Steam Game to My Library…*).
  - **FIFA 20:** add `FIFA20.exe` to Steam as a Non-Steam Game first.
  - Steam should be running. The text next to the switch tells you whether the launcher found a matching Steam entry.
- **Off (default):** the launcher starts the game's `.exe` directly. Choose this if you are not sure.

Each game has its own switch.

### Fix (general repair)

Checks and repairs the most common problems. It shows a list of what it found:

1. **Launcher files** — checks every launcher file against its checksum. If something is damaged, it tells you to restart the launcher (it repairs itself) or run the latest updater.
2. **Crashed-session cleanup** — removes router port forwards left behind if the launcher or PC crashed during a session (only forwards this launcher made).
3. **Hosts file** — if old Anti Revival entries are still in the Windows hosts file, it offers to remove them. Windows asks for approval. **Other entries are never changed.**
4. **Game files** — checks that FIFA 20 / FIFA 21 are where the launcher expects.
5. **Background tasks** — tells you if launcher services are still running without a session.
6. **Other launchers** — tells you if another Anti Revival launcher is open on this PC.

### Fix Ports

Diagnoses everything about ports:

1. **Game ports** — checks whether another program is already using a port the host needs, and **names that program** (for example `Skype (PID 1234)`).
2. **UDP ports** — QoS (17502) and the gameplay relay (31000–31019).
3. **Windows Firewall** — checks the FIFA 21 and FIFA 20 inbound rules. If they are missing or for an old address, it offers to add them (Windows asks for approval). The rules only allow your **local network**.
4. **Router (UPnP)** — finds your router and checks whether internet guests could reach you (your NAT type). It does **not** change anything on the router; the launcher only forwards ports while you host.

### Fix Connection

Diagnoses connection problems:

1. **Network adapter** — is the PC connected to a network, and with which address.
2. **VPN / tunnel** — warns if your internet goes through a VPN, proxy or "TUN" mode (for example NekoRay, Clash, v2rayN). **This is the most common reason ZeroTier play fails.**
3. **ZeroTier** — shows your ZeroTier address if you are connected.
4. **Hosts file** — warns if another program redirects the game's server names.
5. **Internet** — checks that the internet answers.
6. **Host check** — if you pasted a host's code on the Play page, it tests every service of that host and says exactly which one fails.

### Diagnose and fix (3.0.44)

Press **Settings → Diagnose and fix → FIX ALL** for one report covering launcher files, crashed-session leftovers, the hosts file, game paths, background tasks, ports, firewall, router, network, ZeroTier, the pasted host code and the FIFA 21 club database. It offers the existing Windows repair approvals when needed, then runs FIFA 21's database maintenance to repair card/squad mismatches that could prevent a guest club from opening. Stop hosting FIFA 21 first; the button will leave an active host session running and report that the database repair needs hosting stopped. The repair preserves clubs and items; it repairs card references and removes a duplicate Icon squad slot only when that same squad already contains its stand-in. The result also checks recent logs for the known mismatch message.

### Close Game & Background Tasks

Use this when the game froze, the launcher says something is "still running", or you want to clean everything up. After you confirm:

1. It stops your Host or Join session properly (restores the hosts file and router).
2. It closes FIFA 20 / FIFA 21.
3. It closes any leftover launcher services (Python bridge, FIFA 21 server, its database).

Your clubs and progress are saved by the host continuously, so nothing saved is lost. Only a match that is **in progress** at that moment is lost. If another Anti Revival launcher runs on the same PC (same-PC host and guest), its programs are left alone.

### Admin Panel (FIFA 21, version 3.0.1 and newer)

For the **host**: a browser page to view and manage the FIFA 21 server's data (accounts, clubs, coins, cards, packs, match history, modes, rules), protected by the server owner's administrator account: only that one name and password sign in, checked by the server (3.0.3+).

1. Under **Admin Panel (FIFA 21)**, press **START** (or host FIFA 21). Your browser opens `http://127.0.0.1:18448/panel/`.
2. Sign in with the owner's administrator name and password. No other account can sign in, and no administrator can be added.

It manages **every club on your server** (all accounts, not only yours). It shows who is **online** right now and every login. No Discord account is involved.

It opens only on the host PC. Every change is saved to the real club database and listed in the panel's **Admin log**. Full instructions: **ADMIN_PANEL_GUIDE.md**.

### Admin Panel (FIFA 20, version 3.0.4 and newer; redesigned in 3.0.6)

The FIFA 20 host has its own Admin Panel at `http://127.0.0.1:18460/`. It runs with every FIFA 20 host, opens only on the host PC and signs in only the server owner's administrator account (checked by the server; 5 wrong passwords lock sign-in for a minute). Since 3.0.6 it has the FIFA 21 panel's main pages:

- **Dashboard:** clubs, who is online, players searching and matches in progress, the server's status and recent admin actions.
- **Players / Clubs:** set, add or remove **coins**; grant **packs**, **player cards** and **Season XP**; remove a card; set a club's **Division Rivals** division and Skill Rating; see its FUT Champions progress; **block or unblock** an account's sign-in.
- **Matches:** online results on the host.
- **Operations → Match settings:** online **match speed** (game default, Slow, Normal, Fast) and **time of day** (game default, Day, Night, Random), the same for both players.
- **Operations → Access & maintenance:** maintenance mode with a message, a player cap, bypass and blocked lists, and **Back up now** (a safe copy of every club while the host runs).
- **Operations → Logs / Admin log:** the host log with a filter, and every change and sign-in.

The host's own game on its PC is never blocked. Clubs are never reset or deleted from the panel. When not hosting, open it with **Tools 20 → AntiRevival Admin 20.cmd**. The owner can also manage another player's FIFA 20 host from his own PC with **Tools 20 → AntiRevival Remote Admin 20.cmd**, as for FIFA 21: every change is signed with the owner key and saved on that host (which must be hosting, with 3.0.6 or newer).

**FIFA 20 host fix (3.0.4):** a host whose account name belonged to an old 3.0.0 guest pass could not sign in ("The host refused the sign-in … connection closed during framed read"). The host now signs in to that same account, so its FIFA 20 club and progress are kept.

**FIFA 20 seasons (3.0.5):** the FUT Champions leaderboard (Top Players, Regional, Friends) lists every club on the host, Division Rivals shows its weekly rewards with three choices per rank (coins and a pack, double coins, or two packs; one claim a week), and Club > Leaderboards works (Worldwide and regions, Weekly or Monthly, ranked by Skill Rating).

**FIFA 20 (3.0.6):**

- **Online matches start:** Division Rivals (including placement matches), FUT Champions (Weekend League) and online Friendlies. Before 3.0.6 a FIFA 20 host never answered the game's matchmaking request, so no online match could begin. The fix is on the host: the player who hosts needs 3.0.6.
- **Friendlies:** the Friendlies screen lists its game types (Classic, Survival, Headers & Volleys, Long Range, No Rules, Mystery Ball, Swaps, Max Chemistry, Tug of War). **Play Online** pairs two players who chose a shared game type. **Couch** shows community squads to play against. Online friendlies give no coins and never change Rivals or FUT Champions; they have their own win/draw/loss record.
- **Gameplay relay:** as in FIFA 21, a player whose game traffic leaves from another address of the same network (Cloudflare WARP, some mobile and carrier networks) is accepted instead of being dropped, relay ports rest two minutes between matches, and the relay stays open through halftime and the post-match screens.
- In-game names use AntiRevival (the season is now "AntiRevival Season").
- **Not available:** FUT co-op (playing together with a friend against two others) and Play a Friend invites with Friendly Seasons. These need multi-player game groups and game invites, which neither the FIFA 20 nor the FIFA 21 AntiRevival server supports.

**FIFA 20 (3.0.7) — AntiRevival 20 Server:**

- **Its own server database, like FIFA 21.** A FIFA 20 host now keeps clubs, accounts, matches and the transfer market in its own private PostgreSQL database (the same database FIFA 21 uses, on this PC only, port 55420, password protected). The first **Host & Play** after updating moves the clubs into it automatically: every club file is backed up first (`FIFA20Online\host\runtime\backups\pre-postgres-…`), every table is copied and checked (row counts and contents) before the database is used, and the files themselves are left untouched. If the move fails, the host keeps using the files and tries again next time. Stopping the host stops the database.
- **Settings → AntiRevival 20 Server** shows where the clubs are. **Back to files** writes everything played back into club files (the old files and the database copy are both kept); **Move to database** moves them again. Both need the host stopped.
- **One main club per account (portable clubs), as in FIFA 21.** Your club is saved on your PC (`FIFA20Online\clubs\<account>.club.json`) every minute while you play and when you leave, and loaded on whichever FIFA 20 host you join or host, so an account is the same club everywhere. If the host's copy and yours both changed, the launcher shows both and you choose; the copy not chosen is kept (on your PC in `clubs\backups`, on the host in `runtime\club-backups`). A club with cards on a host's transfer market cannot be replaced there until they sell or are taken off. Both the host and the player need 3.0.7; on an older host you play that host's own copy, as before.
- **Friends and Play a Friend.** Add friends by their account names under **FRIENDS** (Join & Play, FIFA 20). While you are signed in, **WHO'S ON** shows each friend: online, in a match, offline, or not on this host, and whether they added you back. Choose **Play a friend: <name>**, your friend chooses you, both press **Online Friendlies** in FIFA 20, and the host pairs you with each other (strangers are kept out for 10 minutes). Friends who list each other are also paired first in ordinary Friendlies, and FUT Champions' **Friends** tab shows them. FIFA 20's own Play a Friend tile and invites still cannot work: the game takes them from its Origin layer (anadius64.dll), which always reports no friends and does not implement invites.
- **Gift packs that open.** FUT Champions and Division Rivals rewards are now real packs, shown with their pack art and delivered to **My Packs** (untradeable), instead of a placeholder picture with players dropped into the club. Weekend League rank I pays 65,000 coins, two Rare Mega Packs, two Prime Gold Players Packs and a Pro Card Pick; every rank has its own packs.
- **Overview for FIFA 20.** The **Overview** page has a **FIFA 21 / FIFA 20** switch. FIFA 20 shows every account on the host you play on: its all-time record, results by competition, and its latest matches with scores.
- **Custom tactics are kept.** Tactics saved in FIFA 20's Custom Tactics are stored with the squad and come back after a restart (they were lost before).
- **Only launcher accounts.** A FIFA 20 host accepts accounts made by the launcher only (Join & Play account codes and the host's guest passes); the old Discord sign-up of the Odyssey server is refused.
- **Fixes:** buying a Player Pick from the Store (e.g. the Flashback pick) failed on hosts using the new database; two login requests FIFA 20 sends (statistics periods, sponsored events) are answered as FIFA 21 answers them.
- **New packs in the Store:** league packs (Premier League, LaLiga, Serie A, Bundesliga, Ligue 1, Rest of World), a 1-of-5 Flashback player pick, Club Kits, Badges, Stadiums, Match Balls, Club Identity and a Consumables pack.
- **New SBCs:** the account SBCs of FIFA 21 (kevin, kxyn, Rageed and Pro Player, with Prime Icon / Pro Card picks) and three **daily** SBCs (Bronze, Silver, Gold) that can be done once a day, resetting at 19:00 UK time.
- **What has and has not been proven:** matchmaking, game setup and the gameplay relay of Division Rivals, FUT Champions and online Friendlies were tested on a 3.0.7 host with two signed-in players exchanging game traffic; the database, its automatic move and **Back to files**, the Admin Panel and portable clubs were tested on copies of real host data. A full online match on an AntiRevival host (kick-off to full time and its result) still needs two players on two PCs to confirm; full matches were only played on the earlier VPS server.

**FIFA 20 (3.0.8) — leavers, as in FIFA 21:**

- Every player who leaves an online match (Division Rivals, FUT Champions, Friendlies) is recorded with the match minute. Leaving before minute 10 is an early leave (minute 0, before kick-off settled, never counts). Two early leaves within an hour block online searches for 1 hour, the next time for 24 hours, and after that until the host lifts it. A blocked player can still search but is never paired.
- **Admin Panel → Matches → Leavers** lists the leaves and the blocks, with a **Lift** button.
- The leave is taken from the staying player's match end; FIFA 20 reports it as a "did not finish" win, draw or loss. This has been tested with recorded data, not yet in a real two-PC match.

**FIFA 20 (3.0.9) — host and guest on the same PC, as in FIFA 21:**

- Two FIFA 20 games can now play on one PC: open the launcher twice, press **Host & Play** in the first, then paste the host's code in the second and press **Join & Play** with another account. Before, the second launcher stopped with "local ports … are already in use".
- Both games use this PC's FIFA 20 ports; the host's Online Client tells them apart by their process, so each game plays as its own account and club (the second launcher registers its game; nothing else changes).
- If FIFA 20 itself refuses to start a second copy, that is the game's limit, not the launcher's; start the second launcher's game with the game files option, not through Steam (Steam usually allows one copy).
- **Match coins:** every online match (Division Rivals, FUT Champions, Friendlies) now pays coins: 5,000 for a win, a draw or a loss by default, set per result in **Admin Panel → Operations → Match settings → Match coins**. A match the opponent left counts for the player who stayed as the result the game shows (win, draw or loss) instead of paying nothing.
- **Time of day:** the Admin Panel's Day / Night / Random setting is sent with the match venue. FIFA 20 itself applies it only to **FUT Champions** matches (see 3.0.10).
- **Friends in the game:** FIFA 20 takes its friends list, friend requests and Play a Friend invites from its Origin layer (anadius64.dll), which always reports no friends; the host cannot add friends there. Friends stay in the launcher (Join & Play → FRIENDS), where online Friendlies pair friends with each other.

**FIFA 20 (3.0.10) — faster, steadier connection to the opponent:**

- **Connecting to the opponent:** the player who presses search second now hosts the match. With two games on one PC, the game you searched in first is in the background, and as host it never reached the pre-match screen; the match then dropped after 7–13 seconds and both games searched again (5 of 7 attempts in the owner's test). On two PCs nothing changes for players.
- After a match that both players left, the next search no longer lands back in the old match (that cost one more failed attempt).
- **Night matches:** Night in the Admin Panel now goes to FIFA 20 three ways: with the match venue in the match create and at kick-off (as in FIFA 21), and as FIFA 20's own online-game time-of-day setting in the match setup (`fifaTourToD`, beside the match speed). FIFA 20's code that finally picks the time for FUT matches is protected, so Night is confirmed only once a real match is played at night.
- **Coins:** every online match pays the Admin Panel's match coins (win / draw / loss). When a player quits, the quitter gets the loss coins and the player who stayed now gets the **win** coins (FIFA 20 reports their end as "no contest", which paid nothing before).

**FIFA 21 (3.1.13):** the Admin Panel can give any card to any account (Icons, custom cards and developer Pro cards included); only the 99 João Félix stays a single copy on the whole server.

**FIFA 21 (3.1.12):** 15 more Anti Revival Icons in the green Icon design, Baby, Mid and Prime: Puskás, Čech, Vidić, Ashley Cole and Fernando Torres, with FIFA's own ratings and stats for each version and their own names (migration 212). The Custom Icons pick now offers 51 Icon cards. (Totti, Cafu, Gerd Müller, McManaman and Yaya Touré are FIFA 22 Icons, which FIFA 21 cannot name.)

**FIFA 21 (3.1.11):**

- Every Anti Revival Icon card (Baby, Mid, Prime) has the rating the owner chose card by card (for example Hazard Prime 97, Iniesta Prime 97, Beckham Prime 96); its stats move with the rating (migration 211).
- Mahrez's 98 card has a new picture (Algeria); Xavi Mid has a new picture (Barcelona celebration).
- A 99 João Félix in the red design (Barcelona), exclusive to Kevin's club: no pack, pick, SBC or Draft gives it.

**FIFA 21 (3.1.10):**

- The green Icon cards are darker, and their players are in FIFA's own Icon colour (the warm monochrome of FIFA's Icon portraits); same design and frame.
- The 57 old Custom Icons on FIFA's white Icon card (Hossam Hassan, El Khatib and the others) are removed from every club: owned cards, squad places (left empty), saved SBC slots and transfer listings (migration 210). The green AR Icons stay.

**FIFA 21 (3.1.9):** Xavi Mid Icon has its own clean photo (3.1.8 showed the same shoot as Xavi Prime).

**FIFA 21 (3.1.8) — card pictures chosen by the owner, cards that fit:**

- Every custom card's picture is the one the owner picked from a full set of options (Ballon d'Or, red, Icon and custom cards).
- **Fit:** the red, green and Ballon d'Or cards keep their notched frame, with shorter shoulders so the rating, position, flag and badge sit inside the card, and the picture is cut to the inside of the frame (no arm or trophy outside the card).
- **Icon cards:** a larger, darker green card; the players in colour, their shirts without club crest or sponsor, like FIFA's own Icons.
- **Custom cards:** most now take their picture from their own card image, so the reward looks like its SBC tile (Messi Flashback, Neymar FUTTIES and others).
- FIFA 21 downloads the new card art once.

**FIFA 21 (3.1.7) — the owner's red and green card designs:**

- The red and green design cards are drawn exactly as the owner's two card images: the notched top and the card's own frame (red edge on the red card, silver edge on the green Icon card). FIFA 21 downloads the new card art once.

**FIFA 21 (3.1.6) — proper borders, dark Icons, cleaner pictures:**

- **Red and green design cards** now have FIFA's full card shape with a proper border (a solid edge and a thin light line inside), so the rating, position, flag and badge sit inside the card, like FIFA's own special cards. FIFA 21 downloads the new card art once.
- The Anti Revival Icons keep their full-size pictures in a dark monochrome like FIFA's Puskás Icon cards. Anything reaching out beyond the player (a raised arm, a trophy, a team-mate) is toned down and fades, so the card shows the player.
- **Cleaner pictures:** every custom card picture is finished with a softened cut-out edge and smoothed photo noise, so it no longer looks pixelated; Mahrez's picture is a cleaned copy of the same photo.

**FIFA 21 (3.1.5) — cleaner pictures:**

- Agüero Prime and Robben Prime Icons have clean, high-resolution pictures (no watermark).
- Ibrahimović Baby and Robben Baby show the player facing the camera; the 99 Benzema Ballon d'Or card shows his face clearly beside the trophy (also on its SBC).

**FIFA 21 (3.1.4) — full-size pictures, new green border, 81+ Promo Pack, Mahrez 98:**

- **Anti Revival Icons** show full-size colour pictures, like the Kanté, Bruno Fernandes and Dembélé cards (no more small faded portraits). Pictures with stock-photo watermarks were replaced.
- **Green Icon design** now has the red card's border shape (notched top and point) with a gold edge.
- **SBC cards full size:** the Ballon d'Or players and the 99 Flashback / FUTTIES cards use full-size pictures.
- **Alisson** has a new picture in his Liverpool kit; **Mahrez** is a **98** (every stat +5) with a sharper copy of his picture.
- **81+ Promo Pack:** the 81+ Promo Player Pick is now a regular pack of **24 players** rated 81+ (same price).
- The **Rageed** SBC is the last tile on the right of its tab.

**FIFA 21 (3.1.3) — every Anti Revival Icon has its own picture:**

- The 36 Anti Revival Icons each show a photo from that stage of the player's career: **Baby** (his first club), **Mid** and **Prime** (his peak), in FIFA's Icon style (warm black and white).
- Version 3.1.3 replaces the 3.1.0 to 3.1.2 builds that were withdrawn; players who still have one of them get this version too.
- FIFA 22 is not in this version yet (it comes once it can be tested with online play).

**FIFA 21 (3.0.48) — hosting works again, smaller update:**

- **Host & Play failed** ("The FIFA 21 server exited") and **Diagnose and fix** reported "Database repair failed (exit 2)": since 3.0.43 the launcher started an older second copy of the FIFA 21 server (fifa21-online\server-runtime) that was never updated, so it did not know the new Icon cards or the repair. The launcher now starts the current server again and the old copy is gone.
- The update is about 340 files and 55 MB smaller (that copy carried its own .NET files).

**FIFA 21 (3.0.47) — Anti Revival Icons (Baby, Mid, Prime), red design cards, fewer SBCs:**

- **New Icon design:** the green design is now the Anti Revival Icon card, redrawn to fill the whole card (no thick inner frame), so the picture, rating and stats have room. 12 Icons get **Baby, Mid and Prime** cards in it (Agüero, Beckham, Xavi, Robben, Hazard, Iniesta, Buffon, Ibrahimović, Rooney, Guillermo Ochoa, Javier Hernández, Bale), each with his own name. The **Custom Icons** pick is back in the Store with these 36 cards. FIFA 21 downloads the new card art once.
- **Red design:** the 8 players who had green cards (Ansu Fati, Dembélé, Alisson, Kimmich, Bruno Fernandes, Sancho, Kanté, Mahrez) are now red design cards.
- **SBCs:** only the Ballon d'Or cards and the 99-rated custom cards keep their SBC (Messi Flashback, Neymar Flashback, Neymar FUTTIES, Ronaldo Icon Moments and the 5 Ballon d'Or). The other custom card SBCs left the list; completions and cards already earned are kept.
- **SBC pictures match the reward:** Messi Flashback, Neymar Flashback and Neymar FUTTIES use the picture of their own card image again, the same picture as their SBC.

**FIFA 21 (3.0.46) — Custom Icons removed from the Store:**

- FIFA 21 takes a card's name only from its own installed player list, so the 57 Custom Icons show their stand-in player's name. The **Custom Icons** pick has left the Store; no new Custom Icons are handed out. Icon cards and unopened Custom Icons picks a club already owns are kept and still open.

**FIFA 21 (3.0.45) — Diagnose and fix repairs the club database:**

- **Settings → Diagnose and fix:** the FIFA 21 club database repair works now (before, it stopped with "argument --apply: expected one argument").
- A host whose Icon cards were still set up the 3.0.40 / 3.1.x way repairs them at its next Host & Play, or when you press Diagnose and fix. Guests' clubs then load without the "squad player ... definition does not declare footballer ..." error. Clubs are kept; only a squad that held an Icon and its stand-in player together gets that Icon's slot emptied (the card stays in the club).

**FIFA 21 (3.0.42) — player pictures as before:**

- The green (teal) and Ballon d'Or cards show their pictures exactly as in 3.0.39 again: full pictures at their earlier size and place (the bigger pictures of 3.0.41 are undone), and their SBC pictures match.

**FIFA 21 (3.0.43) — one-button troubleshooting and repaired Icon squads:**

- Settings now has **Diagnose and fix**. It checks the launcher, Windows setup, ports, network and FIFA 21 club database in one report, applies supported repairs, and scans recent logs for the squad/card mismatch that could stop a guest club from opening.
- Startup migration 205 repairs Icon cards that an older server left linked to their own footballer instead of their stand-in. Existing squads, Draft entries and picks follow the corrected footballer; a duplicate Icon slot is removed only when the same squad already contains that stand-in. Clubs and other items are retained.

**FIFA 21 (3.0.44) — club sync repairs stale squad references:**

- Startup migration 206 repairs existing squad rows whose footballer no longer matches the selected card definition, while keeping the card and the rest of the club intact. If a repair would create a duplicate player in a squad, it removes the stale duplicate slot and keeps its role attached to the remaining slot.
- Club imports now use the host's current card definition for each squad slot and handle duplicate stale slots the same way. This protects later club syncs from bringing back stale squad references and failing with `squad player ... definition does not declare footballer`.

**FIFA 21 (3.0.41) — Icons as before, kits that match the club:**

- **Custom Icons are back to how they were in 3.0.39** (their own faces again). The Icon-name change of 3.0.40 showed reused players' faces and no names; this version undoes it on every host (database migration 203). Clubs, items and squads are not changed. **Icon names are not in this version:** they still show the stand-in player's name, as in 3.0.39.
- **Ribéry plays for FC Bayern** on his 95 AR Red card (club badge, chemistry, and his SBC now asks for 2 FC Bayern players), matching his Bayern kit (migration 204).
- **Kits match the card's club:** Neymar (Nation Player) in PSG's kit, Lewandowski (Nation Player) in Bayern's, Gvardiol (Future Stars) in RB Leipzig's. Green design cards keep national-team kits (Ansu Fati, Alisson, Sancho, Kanté, Dembélé, Bruno Fernandes, Mahrez, Kimmich); red and promo cards show club kits.
- **96 Cristiano Ronaldo Record Breaker** uses your own card picture again (Al Nassr kit, kissing the ball), the same picture as its SBC.
- **SBC pictures:** every custom-card SBC shows the full card image of its reward player. The 7 design SBCs (Ribéry, Ansu Fati, Benzema, Dembélé, Rodri, Kane, Lewandowski) now show the card with its in-game picture (Ansu Fati in the Spain kit, Ribéry at Bayern). FIFA's own player SBCs (Coman, Depay, Kanté, Messi, Sané, Umtiti, Zaha), the Icon SBCs and the Kevin / Kxyn / Pro / Rageed SBCs keep their badges: there is no card image for them.
- New pictures for the custom cards whose picture was small or badly sized (De Bruyne, Coutinho, Falcao, Adama Traoré, Abraham and others), each in his club kit. Card pictures that were already full size are kept.

**FIFA 20 (3.0.41) — always Fast, time of day that works, FIFA 21's packs, FIFA 21's Admin Panel content pages:**

- **Match speed is always Fast** in every online match (Rivals, FUT Champions, Friendlies). It is no longer a setting: the Admin Panel's speed choice is gone. (Before, a saved "Game default" sent nothing and FIFA 20 played Normal.)
- **Time of day (Day / Night / Random) now reaches Rivals and Friendlies:** FIFA 20 took the time for those matches from each player's own game settings, never from the host. Each player's Anti Revival now sets FIFA 20 (in memory, per match) to the time in the host's match reply, so both players play at the same time of day, Random included.
- **Store like FIFA 21:** new **Managers Pack** (30 managers, all different, 15,000 coins) and **Red & TOTW Picks (1 of 5)** (750,000 coins; FIFA 20 has no FUT Champions red cards, so it offers Team of the Week players rated 84+). As in FIFA 21, the league packs and the separate Kits / Badges / Stadiums / Match Balls packs left the Store (the Club Identity Pack holds them all); copies a club already owns still open.
- **Admin Panel → Operations**, as in FIFA 21's panel: **Packs** (on / off sale and price of every Store pack), **SBCs** (show or hide each SBC), **Objectives** (show or hide each Season Objectives group), **Promos** (which promo families packs can draw) and **Cards** (keep a card out of every pack and pick). Nothing a club owns changes; completions, progress and claims are kept.

**FIFA 21 (3.0.39) — card borders, SBC pictures like the game:**

- **SBC pictures** now match the card as FIFA 21 draws it (measured on an in-game 94 Ansu Fati): the player at the same size and place.
- The red, teal and Ballon d'Or design cards now keep their own frame from the owner's design (the notched top, the silver / red edge line and the point at the bottom), in game and in their SBCs. FIFA 21 downloads the new card art once.
- **Icon names:** FIFA 21 takes a player card's name only from its own installed player list; it does not read the name the host sends (checked in FIFA 21's card code). Icons whose player is in that list show his name; the others show the closest name the list has.

**FIFA 21 (3.0.37) — full card pictures, real Icon names, Mahrez, cheaper FIFA Points packs:**

- **Custom cards at full size:** every custom card keeps its large picture, and the shirt now continues behind the name instead of stopping above it, dimmed so the name stays readable (like FIFA's own 94 Salah). De Bruyne, Lewandowski and Neymar (Nation Player), 93 Neymar UCL, both Nkunku cards, Gvardiol, Gyökeres and Adama Traoré use their in-kit photos again; Cristiano Ronaldo and Messi keep their own card images.
- **Design cards and Icons:** the pictures fill the card; photo edges fade out softly instead of showing a box. 95 Kane (red) and 94 Dembélé (teal) have new high-resolution photos (Kane was pixelated).
- **New card:** 93 Mahrez in the teal design, in the Custom Cards pick.
- **Icon names:** on every Icon the picture fades out before the name so it shows in the same gold as Breier, Villa and Iniesta.
- **SBC pictures:** the design SBCs show the card exactly as the game draws it (the same card art FIFA 21 downloads), with the player, rating, flag, club badge, name and stats.
- **FIFA Points prices:** every Store pack now costs a quarter of its old FIFA Points price (for example Custom Cards 500, Custom Icons 1,000, Red & TOTW Picks 2,500). Coin prices are unchanged.

**FIFA 21 (3.0.36) — full-size card pictures, original custom cards back:**

- **Bigger pictures:** the new design cards and all Custom Icons now show the player at full size, like FIFA's own cards (for example 94 Salah): head and shoulders fill the card, nothing is cut off at the sides, and where the shirt runs behind the name it is dimmed so the name stays readable.
- **Custom cards restored:** the 13 custom cards changed in 3.0.35 (De Bruyne, Lewandowski, Messi, Neymar and Cristiano Ronaldo Nation Player, 98 Messi and 93 Neymar UCL, 96 Cristiano Ronaldo Record Breaker, Gyökeres, both Nkunku cards, Gvardiol, Adama Traoré) and the six Pro cards show their original pictures again, exactly as in 3.0.34.
- **SBC pictures:** the design SBCs (Ribéry, Ansu Fati and the Ballon d'Or players) now use the owner's own card design image, frame and all, with the player, rating, flag, club badge, name and stats on it.

**FIFA 21 (3.0.35) — card pictures fixed, 17 more Custom Icons, 99 Ballon d'Or cards, merged packs:**

- **Picture sizes:** every new card's player picture (red, teal and Ballon d'Or designs and all Custom Icons) is now made with the same tool and the same sizes as the custom cards (Pedri, Messi, Neymar, Ibrahimović): the face sits where those cards' faces sit, at the same size, and the picture stops above the name, so every name is readable. No more grey boxes around the head.
- **Custom cards:** 13 custom cards got new photos (undone in 3.0.36).
- **Photos in kit:** the red and teal design cards (Ramos, Kane, Mané, Haaland, Marquinhos, Dembélé, Alisson, Kimmich, Bruno Fernandes, Sancho, Kanté) show photos of the players in their kits instead of FIFA's in-game faces. Icons that showed a retired player, a suit or card art now show a photo from their playing days (Davids, Robben, Matthews, Romário, Ibrahimović, Souness, Breitner, Hansen, Beckham, Totti, Hazard). Icons keep the Icon look: sepia, and no club badge or logo on the shirt.
- **17 more Custom Icons** in the Custom Icons pick: Guillermo Ochoa, Chicharito, Iván Zamorano, Elías Figueroa, Mahmoud El Khatib, Hossam Hassan, David Villa, Gareth Bale, Rafael Márquez, Jorge Campos, George Weah, Oliver Kahn, Juninho Pernambucano, Diego Forlán, Rabah Madjer, Roger Milla and Abedi Pelé. FIFA 21 takes card names from its own player list; the ones it does not have show the closest name it has (Zambrano, Figueroa, Khayat, Hassan, Villa, Márquez, Campos, Weah, Khan, Junio, Folan, Majer, Millar, Pelé), with the Icon's own picture, nation, rating and stats.
- **Ballon d'Or cards are 99 rated:** 99 Benzema, 99 Dembélé, 99 Rodri, 99 Kane and 99 Lewandowski. Their SBCs are now hard: three squads each (a nation squad, a Team of the Week squad and an elite 92-rated squad).
- **SBC pictures:** the design SBCs show the card exactly as the game draws it (the design, the player, rating, position, the real flag and club badge, name and stats), like the Cristiano Ronaldo and Pedri SBCs. The design names (AR Red, AR Teal, AR Ballon d'Or) are now sent to the game for the SBC reward line, which showed "*PLAYER_RARITY_100".
- **One Custom Cards pack:** the Special Designs Pick is now part of the Custom Cards pick (choose 1 of 5, 150,000 coins), which can give any custom card or red/teal design card.
- **Red & TOTW Picks (1 of 5), 750,000 coins** (was 2,000,000): choose one of five FUT Champions red or Team of the Week players rated 84 or higher. The separate TOTW Pack is gone. Packs you already own still open from My Packs.

**FIFA 21 (3.0.34) — Alt+Tab, three new card designs, Ballon d'Or SBCs, Custom Icons, new packs:**

- **Alt+Tab during a match:** you can Alt+Tab out of an online match and come back; the match is no longer ended or counted as a loss or forfeit. The launcher now starts FIFA 21 in a borderless window (it sets this in FIFA 21's own display settings each time), because in full screen Alt+Tab pauses the game and freezes your opponent. Your team plays on without you while you are away.
- **Three new card designs** (red, teal and Ballon d'Or gold) are in the game itself: FIFA 21 downloads their art from the host like any new card type.
- **Ballon d'Or SBCs** (SBC tab, once per club): 97 Lewandowski, 97 Benzema, 96 Dembélé, 96 Kane and 95 Rodri, each shown holding the Ballon d'Or. Also SBCs for 95 Ribéry (red) and 94 Ansu Fati (teal).
- **Special Designs Pick** (choose 1 of 5, 200,000 coins): 95 Kane, 94 Sergio Ramos, 94 Mané, 93 Marquinhos, 93 Haaland (red), 94 Dembélé, 95 Alisson, 93 Kimmich, 93 Bruno Fernandes, 93 Sancho, 93 Kanté (teal).
- **Custom Icons** (choose 1 of 5, 300,000 coins), 40 Icons in the Icon design with Icon-style portraits (sepia, plain shirt, no club badge or logo): Agüero, Hazard, Robben, Beckham, Xavi, Iniesta, Buffon, Ibrahimović, Rooney, Edgar Davids, Totti, Di Stéfano, Gerd Müller, Casillas, Matthews, Charlton, Platini, Romário, Rivera, Neeskens, Zoff, Maier, Cafu, Passarella, Breitner, Jairzinho, Sammer, Facchetti, Keegan, Vogts, Falcão, Xabi Alonso, Yaya Touré, Thuram, Hansen, Boniek, Krol, Souness, Deschamps and Rossi. FIFA 21 takes every card's name from its own player list; the Icons it does not have there show the closest name it has (for example Davies for Davids, Lotti for Totti, Wharton for Charlton, Hoff for Zoff); their picture, nation, rating and stats are the Icon's.
- **Red Picks (1 of 5):** choose one of five FUT Champions red players rated 84 or higher (2,000,000 coins).
- **TOTW Pack:** five Team of the Week players (100,000 coins).
- The league packs (Premier League, LaLiga, Serie A, Bundesliga, Ligue 1, Rest of World) are no longer sold. Copies you already own still open from My Packs.
- New packs can also be bought with FIFA Points.

**FIFA 20 (3.0.33) — friends from other networks can join your host:** when the host PC has a VPN (for example NekoRay) as its main connection, the host's answers to joining players (the latency check on UDP 17502 and the match relay) went out through the VPN with a different internet address, so a friend's Join & Play failed at "Path to host" with "no DirtySDK QoS reply". The FIFA 20 host now sends them from your network card, like the FIFA 21 host already did. Your VPN keeps working for everything else.

**FIFA 21 (3.0.32):** every custom card's player picture was made again with a much better cut-out (no missing shirts, hair or shoulders: Pogba, Messi, Wirtz, Ronaldo, Neymar and the rest), and each player now sits on the card where they sit on the original card image, at the same size; only a player whose hair would be cut by the top of FIFA's picture area moves down a little. No stray badges, flags or logos.

**FIFA 21 (3.0.31):** the custom cards' player pictures were cut out again from the original card images: hair is no longer cut off (Lewandowski), heads no longer float without shoulders (De Bruyne, Messi, Neymar, Ronaldo, Fekir), and the picture fades out at the card's sides instead of ending in a straight line.

**FIFA 21 (3.0.30):** loading your main club on a host no longer loses a squad's players (one squad could arrive empty and hosting then failed at Game endpoints with "usermassinfo HTTP 500"). A squad with a missing slot now shows that slot empty instead of failing sign-in.

**FIFA 21 (3.0.29):** a club last saved by an older version (for example 3.0.27) now loads on a newer host; before, hosting failed at the Club step with "database version 197 ... this host has version 198".

**FIFA 21 (3.0.28 and 3.0.27) — card pictures fixed, every stadium slot open, harder challenges:**

- **Custom card pictures:** every custom card's player picture was refitted. The top of the head no longer gets cut off flat (Lewandowski, De Bruyne, Di María, Fekir and most others), and every head now has the same size and position on the card.
- **My Stadium:** every slot (TIFOs, trophies, goal colours, props, anthem and the rest) can be filled and changed from the start, and every stadium can be chosen, as if all the objectives were done.
- **Store:** the Managers, Consumables, Tifo, My Stadium and Club Identity packs are back in their own Store tab. FIFA 21 has no name for that tab, so it still shows as *FUT_STORE_CAT_KITS_NAME.
- **Harder Custom Card Challenges:** 3 wins by 5 goals or more, 5 wins in a row, 3 matches with 5 goals, 8 clean-sheet wins, 8 wins in a row and 8 wins by 5 goals or more. Cards already earned stay yours.
- **New: Elite Custom Challenges**, 10 long objectives, each paying a custom card: 100 goals, 15 clean-sheet wins, 50 wins, 12 wins in a row, 15 wins by 5 goals, 10 matches with 5 goals, 75 assists, 150 matches, 30 SBCs and scoring in 60 matches. Finishing all 10 pays the 95 Messi.

**FIFA 21 (3.0.26) — custom card pictures, challenges, free stadium and a Managers Pack:**

- **Custom card pictures:** every custom card now shows the player photo from its original image as its card picture, cut out like FIFA's own special cards. One card no longer shows a different FIFA picture.
- **SBCs:** each custom card SBC shows that card's image on its tile, and its reward is the card itself (it goes straight to your Unassigned items).
- **New objectives: Custom Card Challenges.** Win a match by 5 goals, win 3 in a row, win 5 in a row, score 5 goals in a match, win without conceding, and more. Each pays a custom card (Coutinho, Fekir, Milinković-Savić, Mitoma, De Bruyne, Bellingham), and finishing the group pays the 95 Son.
- **Stadium Development is free:** every club gets all Stadium Development rewards (both stadium upgrades, every My Stadium slot and item) automatically the first time it opens FUT; there are no stadium objectives to play any more.
- **Managers Pack** (75 different managers, 15,000 coins or 200 FIFA Points). (3.0.27 moved the club packs back to their own tab.)

**FIFA 21 (3.0.25) — 60 Anti Revival custom cards:**

- **60 new cards** of real players (Neymar, Messi, Mbappé, Haaland, Pedri, Ronaldinho, R9 Ronaldo, Henry and more), each with its own rating, position, club, nation and six stats. FIFA 21 draws them with its own card designs (Team of the Year, Team of the Season, FUT Freeze, Flashback, Icon Moments and so on) and the player's in-game face, not with the original images. Their detailed stats match the card, so they play at the card's level in matches. All are untradeable and never come from ordinary packs, Draft or other picks.
- **19 cards rated 96 or higher are SBCs** (SBC section, next to the account SBCs): one hard challenge each, once per club: players of the card's nation and club, at most 3 from one club, squad rating 88 to 91 and chemistry 90 to 95 depending on the card. The reward is that card.
- **Custom Cards** pack (Store, Promo section, 150,000 coins or FIFA Points): choose 1 of 5 from the other 41 cards.

**FIFA 20 and FIFA 21 (3.0.24) — router problems come with step-by-step fixes:**

- When Host & Play cannot open the ports in your router, the **Router (UPnP)** step now says what is wrong and then lists numbered **How to fix** steps: your router's own page address (for example `http://10.0.0.1`), where to turn on UPnP, which ports to forward to which PC if your router has no UPnP, what to do with a provider modem in front of the router (double NAT), and when only your internet provider can help (shared address / carrier-grade NAT). The **Internet guests** step points to it.

**FIFA 20 (3.0.23) — one stuck connection no longer locks everyone out:**

- When the host's port was open to the internet, a single connection that never finished (the router's own loop-back check, or a stranger's port scan) blocked the host's sign-in door, so the host's own game and every friend timed out ("Online Client … did not pass the host checks: Host bridge … handshake timed out"). Each connection now gets its own 15 seconds; a stuck one is dropped without affecting anyone else.

**FIFA 20 (3.0.22) — hosting no longer hangs at Host services:**

- In 3.0.20 and 3.0.21, Host & Play could stay on **Host services: starting the backend** although the server had started: the FIFA 20 server program held back its ready message, so the launcher kept waiting and stopped it after 5 minutes. The server program now sends that message at once.

**FIFA 20 (3.0.21) — FIFA 21's club data layout and relay checks:**

- **Clubs stored like FIFA 21:** FIFA 20 clubs now live in the same database tables as FIFA 21 clubs: one shared `ultimateteam` set of tables (clubs, items, squads, packs, settlements, SBCs), with each row belonging to its club. The first host start of 3.0.21 moves every club across in one step, checks each one row by row, and keeps the old copy in the database (`club_…__legacy`). If any check fails, nothing is moved and the host keeps the old layout. Coins, cards, squads, packs, Draft runs, SBC progress and match history move unchanged. The Admin Panel's database backup and the rollback to SQLite files also write clubs in the new layout.
- **Gameplay relay check at start (like FIFA 21):** the host now tests its gameplay ports (UDP 31000–31019) as soon as it starts. If another program is using them, the host check says so straight away, instead of the first match failing.
- **Who can join, said plainly:** Host & Play shows an **Internet guests** step, as FIFA 21 does: which address guests on other networks use, which one your home network uses, and how many matches the relay can run at once. If the router could not forward the ports, it says only guests on your network can join, and what to do about it.
**FIFA 20 (3.0.20) — one server program, like FIFA 21:**

- FIFA 20's host now runs as one server program, **AntiRevival20-Server.exe**, the way FIFA 21 runs Aurora21-UltimateTeam-Server.exe. The launcher, the Admin Panel tools and the account tools all use it. Matches, clubs, rewards and settings work exactly as in 3.0.19.
- Your clubs are not moved or changed by this update.

**FIFA 20 (3.0.19) — hosting and connections like FIFA 21:**

- **Routers that could not host:** FIFA 20 now sets up the router exactly as FIFA 21 does. It checks what address the internet really sees (so a router that hides its internet address can still host), checks every port it forwards, and forwards the gameplay ports two at a time, keeping as many as the router accepts. Before, one refused port out of 22 turned internet hosting off; a router that limits port forwards now hosts fewer matches at once instead of none.
- **Accept any connection:** the FIFA 20 firewall rules now accept guests from any address — your home network, ZeroTier, a VPN or the internet — like FIFA 21's. Only the FIFA 20 ports are opened (TCP 44322, UDP 17502, UDP 31000–31019). Old "local network only" rules are replaced the next time you host.
- **Design:** the Play page no longer repeats "Host a session" / "Join a friend's session" under the choice you just made, Stop & Restore looks neutral while there is nothing to stop, and the Overview account box says "All accounts" instead of staying empty.

### Check for Updates

See [section 9](#9-auto-update-system). In short:

1. Download the new `Anti Revival Updater x.y.z.exe` your host or group shares.
2. Put it next to the launcher or leave it in your **Downloads** folder.
3. Press **CHECK FOR UPDATES**. If it is newer than your version, press **INSTALL UPDATE x.y.z**.

You can also press **CHOOSE UPDATER FILE…** to pick the file yourself.

---

## 3. Installation and Setup

### What you need

- Windows 10 or 11 (64-bit).
- Your own legal copy of **FIFA 20** and/or **FIFA 21** for PC, installed.
- About 2 GB free disk space.
- For internet play: either ZeroTier (free) or a router with UPnP / port forwarding.

You do **not** need to install .NET, Python or a database: everything is inside the launcher.

### Install

1. Create a folder, for example `D:\Anti Revival`.
2. Copy `Anti Revival Launcher.exe` into it.
3. Double-click it. If Windows SmartScreen shows "Windows protected your PC", click **More info** → **Run anyway** (the file is not signed with a paid certificate).
4. The first start shows "Preparing" while it unpacks its runtime into `%LOCALAPPDATA%\AntiRevival\LocalFUT\components`. Later starts are faster.

### First-time setup

1. Open **Settings** → **Game files** and check that your game is found (press **BROWSE…** if not).
2. Optional: turn on **Launch via Steam**.
3. Optional: press **Fix Connection** once. If it shows a VPN/tunnel problem, turn that VPN off before playing.
4. Go back to **Play**.

### Upgrading from an older launcher ("Online v2" or earlier)

Versions before 3.0.0 cannot read updates. Replace the old launcher with the new `Anti Revival Launcher.exe` **once**. Your clubs, accounts and settings stay where they are (in `%LOCALAPPDATA%\AntiRevival`) and the new launcher uses them automatically. After that, all future updates come as small updater files.

> **Important:** once a host has run 3.0.0, an old launcher refuses to open that host's club database ("migration version is newer"). That is a safety check: it protects the data. Just use the new launcher.

---

## 4. How to Host a Game

The host's PC runs the game services and stores **everyone's** clubs. Pick the PC that is on most often and has a good connection.

### Step by step (FIFA 21)

1. Open the launcher → **Play**.
2. Click the **FIFA 21** card.
3. Choose the network:
   - **LAN** — everyone is in the same house / on the same router, **or** you use port forwarding over the internet.
   - **ZeroTier** — everyone joined the same ZeroTier network (see [section 7](#zerotier)).
4. Under **Host & Play → YOUR ACCOUNT**, pick your account name (for example `kevin`) or type a new one (3–16 letters, digits, `_`, `.` or `-`).
5. Press **HOST & PLAY**.
6. Windows may ask for approval once or twice (firewall rules, hosts file). Click **Yes**. The launcher explains each change before asking.
7. Watch the session panel. Each line turns **OK** when done: network, firewall, router, database, server, hosts routing, game start, account.
8. When it is ready, an **invite code** appears, starting with `AR21:`. Press **COPY** and send it to your friends (Discord, WhatsApp…).
9. FIFA 21 starts. Play as normal: Ultimate Team, Rivals, FUT Champions, Squad Battles, packs, SBCs…
10. When you are finished, press **STOP & RESTORE**. Everything returns to normal.

**Keep the launcher open while you play.** Closing it stops the host for everyone.

### FIFA 20

Same steps on the **FIFA 20** card. The code starts with `AR20:`.

### Hosting tips

- Every new host session makes a **new code** (it contains a fresh security token). Old codes stop working; always send the newest one.
- Don't host on a PC with an active VPN/proxy "TUN" mode.
- If a step fails, the panel shows the reason in red. Press **OPEN LOGS** for details, or use the tools in **Settings**.

---

## 5. Host Configuration and Code

This section is for curious or advanced users. **Normal players never need to edit anything here.** The launcher writes these files for you.

### How the FIFA 21 host works

```
 Guest PC                                   Host PC
 ┌────────────────┐                         ┌─────────────────────────────────────────────┐
 │ FIFA21.exe     │                         │ Aurora21-UltimateTeam-Server.exe (serve)    │
 │  ↓ hosts file  │                         │   TLS redirector 42230  Blaze 44321         │
 │ 127.0.0.1      │ ── forwarded ports ──▶  │   FUT HTTP 8090  EASW 42232  SSF 10853      │
 │ (launcher      │                         │   QoS 17502 (TCP+UDP)  relay UDP 31000-31019│
 │  forwarder)    │                         │ PostgreSQL (clubs) on 127.0.0.1:55432       │
 └────────────────┘                         └─────────────────────────────────────────────┘
```

1. **Hosts routing.** The game looks up EA's server names (the four `spring18.gosredirector` names). The launcher adds lines marked `# anti-revival-fifa21` to `C:\Windows\System32\drivers\etc\hosts` that point those names to `127.0.0.1`. They are removed by **Stop & Restore**.
2. **Server.** The launcher starts the bundled server twice: `redirector` (the TLS redirector) and `serve` (Blaze, FUT, QoS, gameplay relay). Roughly:

   ```bat
   Aurora21-UltimateTeam-Server.exe serve --host 192.168.1.20 --lsx-mode off --player-identity-mode peer-ip ^
       --gameplay-relay on --gameplay-relay-bind 192.168.1.20 --gameplay-relay-advertised 192.168.1.20 ^
       --gameplay-relay-port-start 31000 --gameplay-relay-port-end 31019 --same-pc-guest-address 127.0.0.2
   ```

   `peer-ip` means each connecting PC is a separate player. The **account claim** (below) then gives that PC its chosen account.
3. **Environment.** The launcher points the server at its folders with these variables (paths shown for a typical install):

   | Variable | Value |
   |---|---|
   | `ULTIMATETEAM_RUNTIME_ROOT` | `%LOCALAPPDATA%\AntiRevival\FIFA21Online\host\runtime` (database, content cache, state) |
   | `ULTIMATETEAM21_USER_CONFIG_ROOT` | `%LOCALAPPDATA%\AntiRevival\FIFA21Online\host\config` |
   | `ULTIMATETEAM_CERTIFICATE_ROOT` | `%LOCALAPPDATA%\AntiRevival\FIFA21Online\host` (the host's own certificates) |
   | `ULTIMATETEAM_DATA_ROOT` | `<runtime>\fifa21-online\runtime-source\ultimateteam21` (players, packs, rules) |
   | `ULTIMATETEAM_POSTGRES_ROOT` | `<runtime>\fifa21-online\postgres` |
   | `ULTIMATETEAM21_ACCOUNT_CLAIM_TOKEN` | a fresh random token per session (only in the server's environment, never in logs) |

4. **Host config file** — `%LOCALAPPDATA%\AntiRevival\FIFA21Online\host\config\config.json`:

   ```json
   {
     "display_name": "Anti Revival Host",
     "database": { "managed_port": 55432 }
   }
   ```

   `managed_port` is the database port. If 55432 is taken, the launcher picks the next free one and keeps it.
5. **Database.** All clubs live in a private PostgreSQL database in `...\FIFA21Online\host\runtime\postgres\data-18`. It only listens on `127.0.0.1` (never on the network). When a new version adds features, the server upgrades this database **in place** with additive steps ("migrations"). Data is never reset.

### The invite code

```
AR21:<host addresses>:<trust anchor>:<account token>
AR21:192.168.1.20,10.43.222.187:MIIB...base64...:3f9c...e1
```

- **Host addresses** — every address guests may use (LAN, ZeroTier, public). The guest tries them in order.
- **Trust anchor** — the public part of the host's own certificate authority. The guest checks the host's server against it, so nobody can pretend to be your host.
- **Account token** — lets guests choose their account on this host for this session. Treat the code like a password for your group; a new session makes a new token.

FIFA 20 codes look like `AR20:<addresses>:44322:<certificate pin>[:<user>:<pass>]`.

### Account claim (how a player gets their own club)

When you press Join & Play, the launcher sends:

```http
POST http://<host>:8090/antirevival/v1/account
{"token": "<token from the code>", "account": "regeed"}
```

From then on, everything the game sends from your PC belongs to account `regeed`. The same account name always opens the same club, case-insensitively (`Regeed` = `regeed`).

### Useful server commands (advanced)

Run these from `%LOCALAPPDATA%\AntiRevival\LocalFUT\components\<version folder>\fifa21-online`, **only while the launcher is not hosting**, with the same environment variables as above:

```bat
Aurora21-UltimateTeam-Server.exe postgres status      :: is the club database running, which port
Aurora21-UltimateTeam-Server.exe postgres start
Aurora21-UltimateTeam-Server.exe postgres stop
Aurora21-UltimateTeam-Server.exe repair-db            :: read-only database check
Aurora21-UltimateTeam-Server.exe repair-db --apply    :: run startup maintenance and check club references
Aurora21-UltimateTeam-Server.exe --help               :: every command
```

> ⚠️ Do **not** run `reset-club` or `grant-all-cards`: they change club data. The launcher never runs them.

---

## 6. How to Join a Game

### Step by step

1. Get the **newest code** from the host (it starts with `AR21:` for FIFA 21 or `AR20:` for FIFA 20).
2. Open the launcher → **Play** → click the same game as the host.
3. Choose the same network type as the host (**LAN** or **ZeroTier**).
4. Paste the code into **Join & Play → HOST'S CODE**. The hint under the box confirms the code type.
5. Pick **YOUR ACCOUNT** (your own name, for example `regeed`). Use the same name every time to keep your club.
6. Press **JOIN & PLAY**.
7. Approve the Windows prompt (hosts file) if asked.
8. Watch the steps: Network → Path to host → Host trust anchor → Account → Game. When all are **OK**, the game starts connected to the host.
9. When finished, press **STOP & RESTORE**.

### What "Path to host" checks

The launcher tests the host's TLS redirector, Blaze, FUT and QoS services on each address in the code and uses the first one where **all** of them answer.

### Joining from the same PC as the host

Two launchers on one PC are supported for the services (host in one window, guest in the other), but **FIFA 21 itself refuses to run twice on one PC**. So for real play, each player needs their own PC.

### If joining fails

| Message | What to do |
|---|---|
| "could not be reached on any of its addresses" | The host must be hosting **now**. Check you both use the same network type. Run **Fix Connection** with the code pasted. |
| "trust anchor" mismatch | The code is from an older host session. Ask for the newest code. |
| "bad_claim_token" / "earlier host session" | Same: ask for the current code. |
| "does not support account selection" | The host runs an old launcher. The host must update to 3.0.0 or newer. |
| ZeroTier: "nothing answered" | Turn off any VPN/proxy TUN mode on **both** PCs, then restart ZeroTier. |

---

## 7. Network and Port Configuration

### Which network should I use?

| Situation | Use |
|---|---|
| Same house / same router | **LAN** |
| Different houses, easiest setup | **ZeroTier** |
| Different houses, host router supports UPnP and has a real public IP | **LAN** (the launcher forwards ports automatically) |
| Host behind carrier-grade NAT (CGNAT); everyone can join one private network | **ZeroTier** |
| FIFA 20 host cannot use UPnP and guests cannot join its ZeroTier network | **Public relay** (see below) |

### Ports used

**FIFA 21 host** (inbound):

| Port | Protocol | Service |
|---|---|---|
| 42230 | TCP | TLS redirector |
| 44321 | TCP | Blaze (matchmaking, sessions) |
| 8090 | TCP | FUT HTTP (clubs, packs, market) |
| 42232 | TCP | EASW |
| 10853 | TCP | SSF |
| 17502 | TCP + UDP | QoS (connection quality) |
| 31000–31019 | UDP | Gameplay relay (in-match traffic) |

**FIFA 20 host** (inbound): TCP 44322 (bridge), UDP 17502 (QoS), UDP 31000–31019 (relay).

### Windows Firewall

When you host, the launcher adds inbound rules in the group **"Anti Revival FIFA 21 Host"** (or "…FIFA 20…"). They:

- open only the ports above,
- apply only to your PC's chosen address,
- accept traffic **only from your local network**.

Windows asks for approval. To check or re-add them, use **Settings → Fix Ports**. To delete them, use **Play → Advanced and diagnostics → REMOVE FIREWALL RULES**. Don't turn your firewall off; you never need to.

### Hosts file routing

The game must talk to your host instead of EA. The launcher adds a few lines to `C:\Windows\System32\drivers\etc\hosts`, each ending with `# anti-revival-fifa21` (or `-fifa20`). They point EA's game server names to `127.0.0.1`, where the launcher's services or forwarder answer.

- Added when a session starts, removed by **Stop & Restore**.
- Lines **without** that marker are never touched.
- If a crash left them behind, **Settings → Fix** offers to remove them.
- If another program (for example an old private-server tool) points the same names elsewhere, **Fix Connection** shows it. Remove those lines yourself if you added them.

### UPnP (automatic port forwarding)

When you host on **LAN**, the launcher asks your router (UPnP) to forward the host ports to your PC **for this session only**, and checks from outside that it works. It never overwrites a forward that belongs to another PC. **Stop & Restore** removes the forwards it made. If UPnP is off on your router, LAN play still works; only internet guests are affected.

### NAT and CGNAT

- **Open / UPnP works:** internet guests can join with your LAN code (it includes your public address).
- **CGNAT (carrier-grade NAT):** your router's internet address starts with `100.64`–`100.127` or differs from what the internet sees. Port forwarding cannot work, so use **ZeroTier**. **Fix Ports** tells you which case you are in.

### Manual port forwarding (if UPnP is off)

In your router's settings, forward the ports in the table above (TCP and UDP as listed) to the host PC's LAN address (shown on the Play page, for example `192.168.1.20`). Give the host PC a fixed LAN address (DHCP reservation) so it doesn't change.

<a id="zerotier"></a>
### ZeroTier

1. Install ZeroTier One (zerotier.com) on **every** PC.
2. One person creates a network at my.zerotier.com and shares the 16-character network ID.
3. Everyone joins it (ZeroTier tray icon → *Join New Network*), and the network owner ticks **Auth** for each member.
4. In the launcher, everyone chooses **ZeroTier** before Host or Join.
5. **Turn off VPNs / proxies with TUN mode** (NekoRay, Clash, v2rayN, WARP…). They capture ZeroTier's traffic and the PCs cannot reach each other. **Fix Connection** detects this.

### FIFA 20 public relay

Use ZeroTier when the FIFA 20 host has no working UPnP and both players can join the same authorized ZeroTier network. For guests outside that network, the launcher's built-in relay client can connect to a separately deployed relay service on a public IPv4 machine. The player release does not include a relay-host folder or a shared relay endpoint; the relay address and private token must be configured by the host under **Host → Relay** after the service is provisioned.

Enter the relay's public address and its generated token under **FIFA 20 → Host → Relay** on the host PC. The token stays between the relay operator and the FIFA 20 host; guests do not need it. The Host & Play code will list both the local/ZeroTier address and the relay when the relay agent connects. Guests on the shared ZeroTier network select **ZeroTier**; guests outside it select **LAN**, which tries the public relay address.

The relay process supports one FIFA 20 host at a time. A `RELAY READY` line confirms the service bound its local sockets; it does not prove internet reachability. Test with a guest on a separate internet connection before relying on it.

### Network-path checks

Before starting the game, the launcher proves the path works: it connects to every required service and checks the host's certificate against the code's trust anchor. A guest's game only starts if this passes, so you see the real reason instead of an endless loading screen.

---

## 8. Troubleshooting

**First, always try:** **Settings → Fix**, then **Fix Connection** (with the host's code pasted), then **Fix Ports** (on the host). They name the exact problem.

### Connection failures

| Problem | Cause | Solution |
|---|---|---|
| Guest: "could not be reached" | Host not hosting, wrong network type, firewall/router blocking | Host presses Host & Play again and sends the **new** code; both choose the same network; host runs **Fix Ports**. |
| ZeroTier: nothing answers | VPN/proxy TUN mode on either PC, member not authorized | Turn the VPN off, restart ZeroTier, check "Auth" on my.zerotier.com. |
| Works on LAN, not over internet | CGNAT or UPnP off | Use ZeroTier, or forward ports manually. |
| Match disconnects mid-game | Unstable Wi-Fi, VPN | Use a cable; turn off VPNs; the host should not download big files during matches. |

### Hosting issues

| Problem | Cause | Solution |
|---|---|---|
| "port is taken by …" | Another program uses a game port | Close the program named by **Fix Ports**; if it's an Anti Revival service, use **Close Game & Background Tasks**. |
| "migration version is newer than this foundation supports" | An **older launcher** tried to open a database a newer launcher already upgraded | Use the newest launcher. Nothing is lost. |
| Host stops when you close the window | Expected | Keep the launcher open while anyone plays. |
| Windows approval refused | You clicked "No" on the UAC prompt | Press Host & Play again and click **Yes**. |

### Game launch errors

| Problem | Solution |
|---|---|
| "FIFA21.exe not found" | **Settings → Game files → BROWSE…** |
| Game closes during start-up on the second PC instance | FIFA 21 does not run twice on one PC; use a second PC. |
| Launch via Steam does nothing | Start Steam first; check the Steam status text; add the game as a Non-Steam Game. |
| Game stuck after a crash | **Settings → Close Game & Background Tasks**, then try again. |

### Failed updates

| Problem | Solution |
|---|---|
| Updater says "Close the Anti Revival Launcher first" | Stop your session, close the launcher, press **Retry**. |
| "No Anti Revival Launcher that supports updates" | You still use a launcher older than 3.0.0. Download the full launcher once. |
| "cannot be applied to the installed version" | Your version is too old for this updater, or a file was damaged. Download the full launcher of that version; your data is kept. |
| The update was interrupted (power cut, closed) | Run the updater again. Your old version keeps working until an update completes. |
| "failed its integrity check" | The updater file is damaged. Download it again. |

### Where are the logs?

- Launcher and sessions: `%LOCALAPPDATA%\AntiRevival\FIFA21Online\logs\` and `%LOCALAPPDATA%\AntiRevival\FIFA20Online\logs\`
- Start-up and updates: `%LOCALAPPDATA%\AntiRevival\LocalFUT\logs\bootstrap.log` and `updater.log`
- Quick access: **Play → OPEN LOGS** or **Advanced and diagnostics → OPEN LOG FOLDER**.

When you ask for help, send the relevant log. Logs never contain passwords or tokens.

---

## 9. Auto-Update System

### For players: how to update

1. Download the new **`Anti Revival Updater x.y.z.exe`** (usually 60–80 MB; most of it is the built-in .NET runtime, plus only the changed game files).
2. Either:
   - **double-click it** (close the launcher first), or
   - put it in the launcher's folder or **Downloads**, open the launcher → **Settings → CHECK FOR UPDATES** → **INSTALL UPDATE x.y.z**. The launcher closes and the updater starts by itself.
3. The updater:
   - finds the version you have installed,
   - checks the launcher is closed (it never replaces files that are in use),
   - builds the new version **next to** the old one: changed files come from the updater, unchanged files are copied from your installation,
   - checks **every file's SHA-256 checksum**,
   - switches the launcher to the new version in one safe step,
   - reads the switch back to confirm it worked.
4. Press **Start launcher**. The top left now shows the new version.

**If anything goes wrong**, your current version is not changed and keeps working. Press **Retry**. If the updater is run when you already have that version, it says "Already up to date". If the installed files are damaged, it repairs them.

**Your data is safe:** the updater only writes inside `%LOCALAPPDATA%\AntiRevival\LocalFUT\components`. It never opens or changes clubs, squads, players, coins, accounts, settings or logs.

### For the release manager: how to publish an update

You need the project folder (with `Publish-AntiRevival-Launcher.ps1`) and its `release-history` folder.

1. Make your changes (server, data files, launcher).
2. If the FIFA 21 server changed, publish it first and copy it into `fifa21-online\`:

   ```powershell
   cd fifa21-server-src
   dotnet publish src/Aurora21.UltimateTeam.Server -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o publish-anti-revival
   Copy-Item publish-anti-revival\Aurora21-UltimateTeam-Server.exe ..\fifa21-online\ -Force
   ```

3. Build the release with a **higher version number**:

   ```powershell
   .\Publish-AntiRevival-Launcher.ps1 -Version 3.0.1 -ReplaceExisting
   ```

4. `SEND TO PLAYERS\` now contains:
   - `Anti Revival Launcher.exe` — the full launcher, for **new** players.
   - `Anti Revival Updater 3.0.1.exe` — for players who **already have** 3.0.0 or newer.
5. Share the updater with existing players and the full launcher with new players.

How it knows what changed: each release saves its file list with checksums in `release-history\<version>\payload-manifest.json`. The next updater includes every file that differs from **any** earlier release, so one updater upgrades every older version (3.0.0, 3.0.1, …). **Keep the `release-history` folder** and never delete a version from it. The previous `SEND TO PLAYERS` folder is backed up automatically to `..\AntiRevival-release-backups\`.

Rules:

- Version numbers must always go up (`3.0.1`, `3.0.2`, `3.1.0`…). The script refuses an equal or lower number.
- The first release (3.0.0) has no updater; it is the starting point.
- The launcher can't check online automatically, because nothing is hosted. "Check for Updates" looks for an updater file on the PC. Share updater files the same way you share the launcher.

---

## 10. Match History and Statistics

Open **Overview** in the left menu (FIFA 21).

### Where the data comes from

All FIFA 21 results are stored by the **host's server**, in the host's club database, linked to each **account's club**. When you host or join, the Overview loads from the host (press **REFRESH** for the newest). The last loaded copy is saved on your PC, so you can look at it later even when no session runs. The line under the title shows where it came from and when.

### What is recorded

From version **3.0.0** on, every finished FIFA 21 match is saved once for each club that played it:

- **Date and time**
- **Competition** — *Division Rivals*, *FUT Champions* (Weekend League), *Squad Battles*, or *Friendly / other*
- **Score** and **result** (W / D / L), as the server settled it (for example, an opponent who quits counts as a loss for them)
- **Opponent** — the other account (for online matches)
- **Your scorers** — which of your cards scored, and how many goals

A no-contest (a match called off before it counted) is not recorded. A replayed result (FIFA sometimes sends the end twice) is saved only once.

### What you see

- **Account** — pick any player on this host (named accounts like `kevin`, `regeed`, `kxyn`).
- **Matches / Wins / Win rate / Goals** — from the recorded matches.
- **Club record** — the all-time win/draw/loss record the server has always kept for the club, in every mode.
- **Competitions** — Rivals and FUT Champions shown separately: played, W-D-L, goals.
- **Top scorers** — the club's cards with the most goals for the club (all modes), with assists and games.
- **Head-to-head** — your record against each of the other players: played, W-D-L, goals for and against.
- **Match history** — newest first, with competition badge, opponent, score, result and scorers.

### Honest data only

Nothing is guessed or invented. Matches played **before version 3.0.0** were never saved by the old server, so they cannot be shown; the history starts with your first match on 3.0.0. If there is no data yet, the page says so.

---

### Your club on every host (FIFA 21)

From version 3.0.2, every account has **one main club**, the same whether you **host** or **join**, on any host.

- **Where your club lives.** Your launcher keeps it on your own PC, in `%LOCALAPPDATA%\AntiRevival\FIFA21Online\clubs\<account>.club.json`.
- **When you host or join.** After your account is confirmed and before FIFA 21 starts, the **Club** step loads your main club into that host's server.
- **While you play.** Your progress is saved back to your PC every minute, and once more when you press **STOP & RESTORE** or close the launcher.
- **When a host has newer progress** (for example, you closed the game there before it saved), the launcher takes that newer copy.

**The first time two different copies meet** (for example, the "kevin" you played on a friend's PC and an older "kevin" on your own PC), a window shows both side by side: coins, players, items, matches and when each was last played. The one played most recently is marked **★ Played most recently**.

- Press **Keep this one as my main club** on the club you really play with. That's the ★ one in almost every case.
- The other copy is **not deleted**. It's saved as a backup: on your PC in `clubs\backups`, and on that host in `host\runtime\club-backups`.
- Press **Cancel** to change nothing. Then nothing starts, and you can press the button again to choose.

After this one choice, the account is the same everywhere.

**Good to know:**

- Everyone must use **3.0.2 or newer**. If you join an older host, the Club step shows a warning and you play that host's own copy.
- FIFA 20 is not covered (it has no club sync).
- The club file is a copy of your progress. Don't edit it: an edited file can be refused, or may break your club.

### Packs and SBCs (FIFA 21, versions 3.0.2 and 3.0.3)

All of these come with the host's server. A player only gets them on a host running 3.0.3 or newer.

**Store → Promo section:**

| Pack | Price | Contents |
|---|---|---|
| Premier League Pack | 50,000 coins | 24 Rare Gold players (75+), all from Premier League clubs |
| LaLiga Pack | 50,000 coins | 24 Rare Gold players from LaLiga Santander clubs |
| Serie A Pack | 50,000 coins | 24 Rare Gold players from Serie A clubs |
| Bundesliga Pack | 50,000 coins | 24 Rare Gold players from Bundesliga clubs |
| Ligue 1 Pack | 50,000 coins | 24 Rare Gold players from Ligue 1 clubs |
| Rest of World Pack | 50,000 coins | 24 Rare Gold players from every other league (Eredivisie, Liga NOS, MLS, Süper Lig, and more). No Icons. |
| kevin / kxyn / Rageed Pack | 50,000 coins | 24 Rare Gold players from their clubs or nations |
| Flashback Pack | 100,000 coins | A **Player Pick**: choose 1 of 5 Flashback players (Robben, Ribéry, Tévez, and more) |
| 81+ Promo Player Pick | same price as the 82+ Player Pick | A **Player Pick** of players rated 81+. Any card can appear (gold, Team of the Week, event promos, Team of the Year), with the same odds as the Promo packs |

Each player pack also has a chance of Team of the Week, event promo and Team of the Year cards from that league. These are the same odds as the kevin, kxyn and Rageed packs.

**Store → club and consumables tab** (the last tab). Each pack gives the most items a pack can hold (75), all different and ones you don't own yet, while there are any left:

| Pack | Price | Contents |
|---|---|---|
| Club Identity Pack | 15,000 coins | 25 kits, 25 club badges and 25 match balls |
| My Stadium Pack | 10,000 coins | 25 stadiums and 50 My Stadium items (pitch line colours, mow patterns, club nicknames, goal songs, tifos) |
| Tifo Pack | 7,500 coins | 75 tifos |
| Consumables Pack | 15,000 coins | 75 consumables, all different: every chemistry style, every position change and 33 manager league cards |

The separate Club Kits, Club Badges, Match Balls and Stadiums packs are no longer sold. If you already own one, it still opens from My Packs.

**Pro cards.** The developers' 99 Pro cards are never sold. Each club can earn one, once, through the **Pro Player** SBC:

- Requirements: squad rating 90, chemistry 100, and at most 2 players from one club.
- Reward: one **Pro Card Pack**, which opens to one random 99 Pro card.

**The kevin, kxyn and Rageed SBCs** now have **fewer requirements**, so every line, chemistry included, shows in game. FIFA 21 shows only six lines. They are also **harder to complete**:

| SBC | Requirements |
|---|---|
| kevin | min. 1 Egyptian, 4 Chelsea, 3 Liverpool · max. 4 from one club · rating 87 · chemistry 97 |
| kxyn | min. 1 Chilean, 2 Brazilian, 2 Spanish · every player from a different club · rating 89 · chemistry 97 |
| Rageed | min. 1 Palestinian, 3 Manchester United, 3 Real Madrid, 2 Juventus (Piemonte Calcio) · rating 89 · chemistry 90 |

The reward is one **Prime Icon Pack**. From 3.0.3 it's a **Player Pick**: choose 1 of 5 Prime Icons. A Prime Icon Pack you already own opens the same way. If you already completed one of these SBCs, it stays completed.

**FIFA Points (3.0.3).** Every club has at least **50,000 FIFA Points**. Clubs that had fewer were raised to 50,000, and clubs that had more keep theirs. New clubs start with 50,000. Every Store pack can be bought with **coins or FIFA Points**: pick the currency in the Store. The points price is the coin price at 75 coins per point (for example, 7,500 coins = 100 points, and 50,000 coins = 670 points).

**FUT Champions any time (3.0.3).** The Weekend League is open **every day, all week**. Every club is entered automatically, so you don't need FUT Champions Points or Division Rivals qualification. Each week (from Friday 07:00 UTC) is a new Weekend League with its own 20 matches, leaderboard and rewards.

## 11. File Structure and Configuration

### Files you get

```
Anti Revival Launcher.exe          the full launcher (everything is inside)
Anti Revival Updater x.y.z.exe     an update (only when a new version is released)
README.md                          this guide
```

### Files on your PC

Everything lives in `%LOCALAPPDATA%\AntiRevival` (paste that into the Explorer address bar).

The launcher offers `Cesar` and `jake` in both games' account pickers. `SEND TO PLAYERS\Tools\Add-AntiRevival-Accounts.bat` asks for one account name, saves it into both games' local account lists, and backs up settings files it changes. The retired `HeftyBoy`, `asouljasdream`, and `asouljadream` names are removed from local settings and rejected by updated launchers. A local account-list entry does not register the account on a host, establish network reachability, or delete an existing server account; the selected name is claimed through the normal FIFA 20 or FIFA 21 host flow.

| Folder / file | What it is | Edit it? |
|---|---|---|
| `LocalFUT\components\<id>\` | The unpacked launcher runtime (Python, servers, database program, app). One folder per version. | **No** |
| `LocalFUT\components\active.json` | Which updated version the launcher uses. Written by the updater. | **No** |
| `LocalFUT\launcher-location.json` | Where your launcher exe is (so the updater can restart it). | No |
| `LocalFUT\logs\` | Start-up and updater logs. | No (send them for help) |
| `FIFA21Online\settings.json` | FIFA 21 launcher settings: game path, accounts, Steam, network mode. | Better use the launcher |
| `FIFA21Online\host\runtime\postgres\data-18\` | **The FIFA 21 club database (all clubs of everyone).** Only on the host. | **Never** |
| `FIFA21Online\host\config\config.json` | Host database port and name. | Only if told to |
| `FIFA21Online\host\certs\` | The host's own certificates (made on the host PC, never shared). | **Never** |
| `FIFA21Online\overview-cache.json` | Last loaded Overview. Safe to delete (reloads from the host). | No |
| `FIFA21Online\clubs\<account>.club.json` | **Your main FIFA 21 club** for that account (3.0.2+). Back it up with your other data. | **Never** edit |
| `FIFA21Online\clubs\backups\` | Earlier copies kept whenever a club was replaced. | No (delete old ones only if you are sure) |
| `FIFA21Online\host\config\panel-admins.json` | Old Admin Panel administrators file (3.0.1/3.0.2); ignored since 3.0.3. | No |
| `FIFA21Online\host\runtime\logs\panel-audit.jsonl` | The Admin Panel's activity log. | No |
| `FIFA21Online\logs\` | FIFA 21 session logs. | No |
| `FIFA20Online\` | The same for FIFA 20 (settings, host data, logs). | Better use the launcher |
| `instances\` | Which launchers are running (for same-PC play). | No |

### Backing up your clubs (host)

1. Stop the host (**Stop & Restore**) and close the launcher.
2. Copy the whole folder `%LOCALAPPDATA%\AntiRevival\FIFA21Online\host` somewhere safe.

To move the host to another PC, copy that folder to the same place on the new PC (with the launcher closed on both).

### What not to do

- Don't delete `FIFA21Online\host` — that deletes everyone's clubs.
- Don't edit the hosts file lines that end in `# anti-revival-…` by hand while a session runs.
- Don't run an older launcher against a host that already ran a newer one.

---

## 12. Frequently Asked Questions

**Is my club saved if I close the game?**
Yes. The host saves every change immediately (packs, coins, squads, results). Closing the game or launcher never resets clubs.

**Where is my club stored?**
On the **host's** PC, in its club database. If you host yourself, it's on your PC. Use the same account name every time to get the same club.

**Why did my club look different when I joined a friend?**
Before 3.0.2 each host kept its own copy of every account. From 3.0.2 your launcher carries your one main club to every host. The first time, choose your real club in the window (the ★ one).

**Can I play on a different PC?**
Yes. Use the same account name when you join the same host.

**Do I need to download the whole launcher for every update?**
No. Download only the small updater file. You need the full launcher only once when moving from a version older than 3.0.0, or if you are new.

**The updater says "Close the launcher first". Why?**
It never replaces files that are in use. Stop your session, close the launcher, press **Retry**.

**Will updating reset my club or coins?**
No. Updates only replace launcher files. The club database is upgraded in place and keeps everything.

**Can two people host at the same time?**
Each host is a separate "world" with its own clubs. Pick one host for your group so everyone's progress stays in one place.

**Why does Windows ask for approval?**
Only for the firewall rules and hosts file entries, both needed for online play. The launcher explains each change first, and **Stop & Restore** undoes them.

**My antivirus or SmartScreen warns about the exe. Is that normal?**
The launcher isn't signed with a paid certificate, so Windows may warn the first time. Choose **More info → Run anyway** if you trust where you got it.

**Why don't I see my matches from last week in Overview?**
Match history is recorded from version 3.0.0 on. Older matches were never stored, so they cannot be shown (your club's all-time W-D-L record is still shown).

**What is the difference between Rivals and FUT Champions in Overview?**
*Division Rivals* matches are your weekly ranked games. *FUT Champions* are Weekend League matches. Each is labelled and counted separately.

**Can I use a VPN while playing?**
Avoid it. VPNs and proxy "TUN" modes break ZeroTier and add lag. **Fix Connection** tells you if one is active.

**How do I fully clean up after a crash?**
**Settings → Close Game & Background Tasks**, then **Settings → Fix**.

**Who do I contact for help?**
Your group's host or the person who sent you the launcher. Send them the logs (see [Troubleshooting](#where-are-the-logs)).
