# Anti Revival Admin Panel — Guide (version 3.0.3)

The Admin Panel lets the **host** (the person whose PC stores everyone's FIFA 21 clubs) look at and manage the server's data in a web browser: accounts and clubs, coins, cards, packs, match history, game modes, rules and more. Every change goes straight into the real club database, and every change is written to an activity log.

This guide uses simple steps. You do not need to be a developer.

**Quick start**

1. Update to 3.0.1 (run `Anti Revival Updater 3.0.1.exe`, or use the full 3.0.1 launcher).
2. Open the launcher → **Settings** → **Admin Panel (FIFA 21)**.
3. Press **START ADMIN PANEL** (or just host FIFA 21; the panel then runs with the host). Your browser opens the panel.
4. Sign in with the server owner's administrator name and password.

Only the server owner's one administrator account can sign in (3.0.3 and newer). The server itself checks it, so no other
name or password opens the panel, and no administrator can be added in the launcher.

---

## 1. What the Admin Panel does

It is the FIFA 21 server's own management website, protected by the server owner's administrator account. It shows **live data from the host's database** (nothing is invented or copied), and it lets that administrator change supported data.

| Page (left/top menu) | What you can do |
|---|---|
| **Dashboard** | Server status (services up/down), number of clubs, coins held, recent logins, activity, database connection. |
| **Players / Clubs** | Search all accounts (every club on the server). Open one to see the club (coins, points, items, squads, unopened packs, Season XP), its inventory, modes progress, access and its edit history. Edit balances, grant or remove cards/items/packs, grant Season XP. |
| **Matches** | Every finished match recorded since 3.0.0: account, competition (Division Rivals, FUT Champions, Squad Battles, Friendly), opponent, score, result, scorers. Filter, search, page through, see totals and win rate. Remove a wrong record. |
| **Cards** | Browse the whole card catalogue with filters and sorting; edit cards (changes are reviewed before publishing). |
| **Packs / Picks** | Store packs, contents and odds, the store lineup, gift packs, simulations. |
| **Promos**, **Schedule** | Promo pools, buckets, promo and Icon rotation dates. |
| **Modes** | Division Rivals, Squad Battles, FUT Champions (Weekend League) and Draft settings, and per-club progress. |
| **SBCs**, **Objectives**, **Rules** | Squad Building Challenges, objectives/Season Pass, game rules. |
| **Changes** | Content edits waiting to be published; publish, discard, or revert published changes. |
| **Access & maintenance**, **Matchmaking**, **Leavers**, **Market log**, **Logs** | Operations: new-match pause, live searches/matches, players who leave early, market sales, server logs. |
| **Admin log** | Who changed what and when, including refused attempts, sign-ins and sign-outs. |

**Every club, every player (3.0.3).** The panel manages every club on your server, not only yours: kevin, kxyn, regeed and any other account. Granting cards, items or packs, changing coins and FIFA Points, removing items and resetting progress all work on any club. That includes clubs made by a game that joined without an account name (shown as `Player123456`). No Discord account is needed: players are the Anti Revival accounts they chose in the launcher.

**Who is online.** While you host, the Dashboard shows who is connected right now and every login, and the Players list marks each connected account **online**.

The bottom bar always shows the **connection**: `● Connected · updated <time>`, or `● Server not reachable … retrying` when the server is off. It also shows who is signed in and a **Sign out** button.

## 2. How to install and start it

There is nothing extra to install. The panel is part of the FIFA 21 server inside the launcher (version **3.0.1** or newer).

**Install 3.0.1:**

- Existing 3.0.0 players: double-click `Anti Revival Updater 3.0.1.exe` (close the launcher first). It adds only the changed files and keeps all clubs and settings.
- New PCs: use the full `Anti Revival Launcher.exe` from the 3.0.1 folder.

The launcher shows `v3.0.1` at the top left when it is installed.

**Start the panel. There are two ways:**

| Way | When to use | What happens |
|---|---|---|
| **Host FIFA 21** (Play → Host & Play) | You are hosting anyway | The host server also serves the panel. |
| **Settings → START ADMIN PANEL** | You only want to manage data, without hosting | The launcher starts the server with its database on this PC only (`127.0.0.1`). It makes no hosts-file, firewall or router changes. |

Then press **OPEN ADMIN PANEL**, or type this address in your browser:

```
http://127.0.0.1:18448/panel/
```

If you press **Host & Play** while the panel-only server runs, the launcher stops it first, then starts the host, which serves the panel itself. Two servers never open the same database.

## 3. How to configure the server connection

You do not need to configure anything: the launcher always connects the panel to **the host database of this PC**. That is the same database Host & Play uses, in `%LOCALAPPDATA%\AntiRevival\FIFA21Online\host`.

The facts that matter:

- **Address:** `http://127.0.0.1:18448/panel/` (port **18448**, fixed).
- **Where it can be opened:** only on the host PC. The server listens on `127.0.0.1` and refuses requests that come through a proxy, from another website, or with a foreign `Host` header. Other PCs on your network cannot open it, by design.
- **Which data:** the panel manages the database of the PC it runs on. To manage the clubs your friends play on, open it on the PC that hosts them.

For advanced users who must manage a host remotely: the panel accepts a private SSH tunnel to the host PC, because the tunnel arrives as `127.0.0.1`. This needs an SSH server that you set up yourself on the host PC (Windows "OpenSSH Server" feature). Then, on your own PC:

```bat
ssh -L 18448:127.0.0.1:18448 YOUR_WINDOWS_USER@HOST_PC_ADDRESS
```

While that window stays open, browse to `http://127.0.0.1:18448/panel/` on your PC. Never forward port 18448 on your router.

## 4. How to log in as an administrator

There is exactly **one administrator**: the server owner's account, built into the server (3.0.3 and newer). It cannot
be created, changed or removed in the launcher or from the command line, and an old `panel-admins.json` file is ignored.

**Sign in:** open the panel, then type the owner's administrator name and password and press **Sign in**.

- The name is not case-sensitive.
- A session lasts 12 hours, or until you press **Sign out** or the server restarts.
- After 5 wrong passwords, sign-in is locked for 60 seconds.

## 5. How to view and search data

| To see… | Go to |
|---|---|
| Accounts and clubs | **Players / Clubs** → search box (name or persona id) → click a row. |
| A club's coins, points, items, squads, unopened packs | Players / Clubs → the account → **Overview** tab. |
| A club's cards and items | the account → **Inventory** tab (choose the pile: club, unassigned, transfer list…). |
| A club's Rivals / Squad Battles / FUT Champions / Draft progress | the account → **Modes** tab, or the **Modes** page. |
| What was changed on a club | the account → **Log** tab (every panel edit, with the administrator's name). |
| Cards | **Cards** → search, filters (position, nation, league, club, rating, type), sort by any column. |
| Packs and their contents | **Packs / Picks** → Catalogue (open a pack to see its contents and odds). |
| Match results and statistics | **Matches** → filter by account, competition (Rivals / FUT Champions…), result; search an opponent. |
| Who did what in the panel | **Admin log** → search box. |

Press **Ctrl K** anywhere to search players, cards and packs.

## 6. How to edit data and save changes

There are two kinds of change:

1. **Club changes** (coins, points, granting cards/items/packs, Season XP, removing items) are saved **immediately**. Each runs in one database transaction, so it is either fully saved or not at all.
   - Example: Players / Clubs → open the account → Overview → change the coins → save. A green message confirms the change, and the page reloads with the new value.
2. **Content changes** (cards, packs, promos, SBCs, objectives, rules, the store lineup) are **staged first**: a banner "N changes saved for publication" appears. Open **Changes**, review them, then press **Publish**. Until then, the game still uses the old values.

The server checks every value before saving (for example, coins must be whole numbers from 0 to 99,999,999). A refused change shows a red message with the reason and changes nothing.

## 7. How to create or delete records safely

- **Create:** grant cards, items or packs to a club (Players / Clubs → account), create packs (Packs / Picks → New pack), and create SBCs/objectives.
- **Delete:**
  - Removing an item from a club deletes only that item.
  - Deleting a pack is checked first: the panel shows what depends on it, and you must confirm.
  - Removing a match record (Matches → Remove → confirm) deletes only that history row. It never changes coins, the club record or Rivals progress.
- Every delete asks for confirmation first, and every create or delete appears in the **Admin log**.
- **Never use "reset club"** (on a player's page or in the server tools) unless you really want that club emptied. It cannot be undone except from a backup ([section 11](#11-how-to-back-up-and-restore-data-before-major-changes)).

## 8. How to verify that changes were saved

1. After saving, the green message appears and the page reloads its data **from the server**. What you see is what the database holds.
2. Press **Refresh** on the page (or **Refresh all** in the bottom bar) to read everything again.
3. Open **Admin log**: your change is listed with **Done**, the time and your name. A refusal shows **Refused** and the reason.
4. For club changes, the account's **Log** tab lists the edit too.
5. Saved changes survive restarts: you can stop and start the panel or the host, and the values stay. This was tested: coins changed in the panel were still there after a server restart.

## 9. How to refresh data and check the server connection

- Pages refresh by themselves: the status bar every 10 s, Matches every 30 s, Admin log every 15 s. Press **Refresh** or **Refresh all** any time.
- Bottom bar:
  - `● Connected · updated 11:11:33 PM` means everything is current.
  - `● Server not reachable (data from … may be out of date); retrying every 10s` means the server stopped. The panel tells you that what you see may be old, and it reconnects by itself when the server is back.
- In the launcher, Settings → Admin Panel shows `Running …` or `Stopped.`.

## 10. Troubleshooting

| Problem | Cause | Solution |
|---|---|---|
| Browser: "This site can't be reached" | The panel isn't running | Launcher → Settings → **START ADMIN PANEL**, or host FIFA 21. |
| "Wrong administrator name or password" | Typo, or not the owner's account | Only the server owner's administrator account can sign in. |
| "Too many failed sign-ins" | 5 wrong passwords | Wait one minute. |
| "Sign in first" / back on the sign-in page | Session ended (12 h, sign-out, restart) | Sign in again. |
| START ADMIN PANEL: "These ports are already used…" | Another program uses a FIFA 21 port | Settings → **Fix Ports** names the program; close it. |
| START ADMIN PANEL: "This PC is hosting FIFA 21" | The host already serves the panel | Just press **OPEN ADMIN PANEL**. |
| "Server not reachable" in the bottom bar | The server stopped (host stopped, launcher closed) | Start it again; the panel reconnects automatically. |
| A red message when saving (validation) | The value isn't allowed | Read the message, fix the value, save again. Nothing was changed. |
| "The panel hit an error; see the server log" | Unexpected server/database error | Look at the logs (below); nothing half-saved remains, because each change is one transaction. |
| Database errors at start-up | Database not reachable | Settings → **Fix** / **Close Game & Background Tasks**, then start again. |

**Logs:**

- `%LOCALAPPDATA%\AntiRevival\FIFA21Online\logs\admin-panel-server.log` — the panel-only server.
- `%LOCALAPPDATA%\AntiRevival\FIFA21Online\logs\host-server.log` — when hosting.
- `%LOCALAPPDATA%\AntiRevival\FIFA21Online\host\runtime\logs\ultimateteam.log` — server details.
- `%LOCALAPPDATA%\AntiRevival\FIFA21Online\host\runtime\logs\panel-audit.jsonl` — the Admin log file.

## 11. How to back up and restore data before major changes

**Back up (recommended before big edits, deleting packs, or any reset):**

1. Launcher → Settings → **STOP ADMIN PANEL**, and stop any host session (**Stop & Restore**).
2. Close the launcher.
3. Copy the whole folder `%LOCALAPPDATA%\AntiRevival\FIFA21Online\host` to a safe place (for example `D:\Backups\host-2026-10-15`). It holds the club database, configuration and certificates.

**Restore:**

1. Stop everything and close the launcher (as above).
2. Rename the current `...\FIFA21Online\host` to `host-old` (do not delete it until the restore works).
3. Copy your backup folder back as `...\FIFA21Online\host`.
4. Start the launcher and the panel; check the data.

Content edits can also be undone without a full restore: **Changes → History → Revert** stages the old values. Then publish.

## 12. How to stop and restart the Admin Panel

| Action | How |
|---|---|
| Stop (panel-only server) | Launcher → Settings → **STOP ADMIN PANEL**. This also stops its database. |
| Stop (with the host) | Play → **STOP & RESTORE** stops the host and its panel. |
| Restart | Press **START ADMIN PANEL** again (or host again). Then sign in again. |
| Closing the launcher | Stops the panel-only server and the host automatically. |
| Something stuck | Settings → **Close Game & Background Tasks**, then start again. |

## 13. Who can sign in, and how the panel is protected

- **One administrator:** only the server owner's account signs in, with full access. The **server** checks the name and
  password on every sign-in and refuses every request without a valid session, whatever the browser or launcher does.
- No administrator can be added, changed or removed: the launcher has no such setting, and
  `Aurora21-UltimateTeam-Server.exe panel-admin set` / `remove` refuse. Any `panel-admins.json` file is ignored.
- **How it is protected:**
  - Loopback only (port 18448 on `127.0.0.1`); never forward it on your router.
  - The server holds only a salted PBKDF2-SHA256 hash of the password (210,000 rounds), never the password itself. No password, database password or key is ever sent to the browser.
  - The session cookie is HttpOnly and SameSite=Strict.
  - Sign-in locks out after 5 failures.
  - Cross-site and proxied requests are refused.
  - Every change and sign-in is logged.
- **Owner remote management (3.0.3, latest update):** while you host, the server owner can manage the accounts on your
  host from the owner's own PC. Such a change is accepted only when it is signed with the owner's private key (your
  server holds only the public key), is fresh, is used once and is meant for your server; no password crosses the
  network. Your own Admin Panel applies it and logs it in `panel-audit.jsonl` as `kevin (remote)` with the sender's address.
- **Good practice:** never share the administrator password; sign out when you are done; back up before big changes.
- **Access & maintenance page:** the "maintenance" and Discord role settings there are not used by Anti Revival: players are your Anti Revival accounts, never Discord accounts. The **new-match pause** does: while it is on, no new online match starts. Leave it off unless you mean it.

## 14. Files and settings: what you may change

| File / setting | Change it? |
|---|---|
| `...\FIFA21Online\host\config\panel-admins.json` (from 3.0.1/3.0.2) | Not used any more (3.0.3 ignores it). Safe to leave. |
| `...\FIFA21Online\host\runtime\logs\panel-audit.jsonl` | No (it is the Admin log). It's safe to copy it for your records. |
| `...\FIFA21Online\host\runtime\postgres\` (the club database) | **Never** touch these files; use the panel. Back up the whole `host` folder instead. |
| `...\FIFA21Online\host\config\config.json` | Only if told to (database port). |
| `...\FIFA21Online\host\certs\` | **Never.** |
| Panel content (cards, packs, rules…) | Yes, through the panel; review in **Changes** before publishing. |
| `%LOCALAPPDATA%\AntiRevival\LocalFUT\components\` | **No** (launcher program files; the updater manages them). |
| Port 18448 | Fixed; don't forward it on the router. |

---

*This guide describes Anti Revival Launcher 3.0.1. Matches before 3.0.0 were never recorded by the server, so the Matches page starts with your first match on 3.0.0 or newer.*
