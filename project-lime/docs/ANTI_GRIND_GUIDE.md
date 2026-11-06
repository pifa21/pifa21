# Anti Grind: Discord sign-in, dashboard, friends and tournaments

Operator and player guide for the Anti Grind platform (2026-11-06). The pieces:

| Piece | Where | What it does |
|---|---|---|
| Hub | VPS, `services/hub` → `/opt/antirevival/hub`, unit `ar-downloads` (HTTP 80) | Discord sign-in, sessions, dashboard data, friends, tournaments, scheduling, notifications, forfeits. Still serves `/launcher/*` (downloads, updates) exactly as before. |
| Hub database | VPS `/var/lib/antigrind-hub/hub.sqlite3` | Users, friends, tournaments, fixtures, notifications, audit log. Backed up nightly with the game databases (`/var/backups/antirevival/hub-*.sqlite3`, 14 days). |
| Secrets | VPS `/etc/antirevival/hub.env` (root:antirevival 640) | Discord client secret, bot token, the hub's admin token. Never in Git, the launcher, logs or screenshots. |
| Launcher | `source/launcher` | Discord sign-in screen, Home dashboard, Play, Tournaments, Friends, Matches; notifications with sound; Discord Rich Presence. |
| Anti Revival Tools | `tools/Anti Revival Tools` | General → **Tournaments** (all administration) and **Discord & players** (secrets, invite, account links, blocks). |
| Game servers | FIFA 21 `FutEndpoint`/`LauncherFriends`/`MatchmakingRegistry`; FIFA 20 bridge `friends` op | Friends first in Online Friendlies; a tournament match (or Play with a friend) pairs the two players only with each other. |

## 1. One-time setup

### Discord Developer Portal (application 1554984399089701005)
Only the owner can do this (it needs your Discord login):
1. https://discord.com/developers/applications/1554984399089701005/oauth2 → **Redirects** → add exactly
   `http://127.0.0.1:47613/callback` → Save.
2. Same page: **Client Secret** → Reset Secret → copy it. Do not paste it anywhere else.
3. Optional, for "add players to the server" and match DMs: **Bot** → Reset Token → copy; invite the bot to your server
   with the *Create Instant Invite* permission (OAuth2 → URL Generator → scope `bot`). Copy your server id (Discord
   Developer Mode → right-click the server → Copy Server ID).
4. Optional: **Rich Presence → Art Assets** → upload the AG logo with the name `logo` (the launcher's presence uses it).
5. No interaction endpoint, privileged intents or other scopes are needed. Scopes used: `identify` (and `guilds.join`
   when a bot token and server id are set).

### Anti Revival Tools → Discord & players
- **Set client secret** (and optionally bot token, server id, invite link). Each goes to the VPS over SSH through stdin,
  is written to `hub.env`, and the hub restarts. The page only ever shows "set (hidden)".
- **Account links**: the Discord account is the only identity (no usernames, no account picker). The existing accounts
  are linked by Discord username and applied at every sign-in:

  | Discord username | Account |
  |---|---|
  | `kev___1` | kevin |
  | `yellowbelly98` | Cesar |
  | `kxyn.` | kxyn |
  | `dz.p` | Lime |
  | `rageed_goat` | Rageed |

  Anyone else gets a new account named after their Discord username. *Edit links* adds more.
- **Players**: everyone who signed in. **Link account** moves a game account (and its clubs in both games) to that
  Discord user.
- Every other old account was removed (FIFA 21 clubs detached with a backup first; restorable with
  `antirevival-accounts rename21`).
- **Block** signs a Discord user out and refuses their sign-in. **Test notification** sends them a sound notification.

### Server (already done by the installer; for a new VPS)
```bash
sudo bash deploy/linux/install-hub.sh /path/to/services/hub
```
It installs the hub, creates `hub.env` with a random admin token, replaces the old download server unit (same name, same
port, same log format) and checks `/api/health` and `/launcher/latest.json`. Requirements: Python 3.10+ (VPS: 3.12),
`psql` (installed with PostgreSQL), TCP 80 open (already). Admin requests: `sudo antigrind-hub admin GET /admin/status`.

## 2. Tournaments (Tools → Tournaments)

1. **New tournament** → name. Then set: game (FIFA 21 / FIFA 20), type (*Friendly Competition*: Classic house rule;
   *Online Friendlies*: the house rule you type), format (*Knockout, one match*; *Knockout, two legs*; *Groups, then
   knockout* with groups and qualifiers per group; *League* with 1 or 2 legs), max teams, rules, prize, first-round time
   (your time; empty = you schedule each match), days between rounds, match window (default 30 minutes). **Save settings**.
2. **Open applications**: it is published in every launcher (Tournaments page) and players get a notification. Players
   apply with a team name; you **Approve** or **Reject** (with an optional reason they see).
3. **Make the draw**: a random draw of the approved teams. Byes are given automatically when the count is not a power of
   two. With a first-round time, round 1 is scheduled at once; each later round is scheduled `days between rounds` after
   the previous round once it is decided (and never sooner than an hour from then).
4. **Fixtures**: per match — set or move the time (*Set time*), enter or correct a result (*Save result*; a level knockout
   needs *winner*: penalties or a ruling), change the opponents (*Save opponents*), *Void*, *Reopen*, *Note*. A
   correction re-routes the bracket while the next match is not played yet; elimination flags follow.
5. Teams: *Eliminate/Qualify*, *Winner* (finishes the tournament), *Replace player* (a withdrawal after the draw).
6. **Audit log**: every administrator, player-schedule and scheduler decision with its previous values.

### Scheduling
- The administrator sets times (step 3/4), or the two players agree: in the launcher, *Propose time* → the opponent
  *Accept*s (then it is the schedule) or declines. Every change notifies both players. Times are stored in UTC and shown in
  each player's own time zone.

### Playing a match
- From 15 minutes before the time, the launcher shows the match on Home and Play. The player presses **Check in & Play**
  (or Play): the launcher checks in with the hub and tells the game server who the opponent is. In the game, both choose
  **Online Friendlies** (Friendly Competition: *Classic*). The server pairs them only with each other.
- The result comes from the game server's database by itself (FIFA 21 match history, FIFA 20 match results); nobody
  types it in.

### Notifications
Launcher toast with a sound (Settings → sound on/off), plus a Discord DM when a bot token is set: 15 minutes before,
at the time, 10 minutes before the deadline, when the opponent checks in, schedule changes, results, forfeits,
application decisions, friend requests. Each notification has a key per player, so none is sent twice — not after a
hub restart, not by two scheduler passes, not after a launcher restart (the launcher remembers the last one it showed).

### Forfeits (scheduled time + match window, server clock)
- Only one player checked in → that player wins 3-0 by forfeit.
- Neither checked in → double forfeit: in a knockout nobody advances (the other side gets a walkover).
- Both checked in but no result → **under review**: you decide.
- Never when: a result exists, the match is being played at the deadline (the hub waits up to 3 hours for its result),
  the match was rescheduled, or you edited it (*Save opponents/Note/Void* lock it against the scheduler). A real game
  result that arrives after a scheduler forfeit replaces the forfeit; your own result is never replaced.

## 3. Friends
Launcher → Friends → type a Discord username → *Add friend* (they must have signed in once). They accept in their
launcher. Friends see each other's status (online, in game, in a match). In Online Friendlies friends meet each other
first; **Play with** pairs you only with that friend (who chooses you too) for 45 minutes (FIFA 21) / 10 minutes,
renewed at Play (FIFA 20). The game's own friends list and invites come from the Origin layer, which Anti Grind does not
replace; friends play through the server's Friendlies pairing instead.

## 4. Players: setup
1. Install / update the launcher (it updates itself; new players download `http://20.217.82.57/launcher/Anti-Grind-Launcher.exe`).
2. Open it → **Sign in with Discord** (required: there is no other sign-in) → approve in the browser → back in the launcher. Signing in again is only needed
   after *Sign out* or a block.
3. Home shows your Discord profile, status, coins and record in both games, your next tournament match, friends and
   notifications; it refreshes every 20 seconds. Matches shows your matches against other players.

## 5. Distribution and updates
Publish from Tools → Launcher updates (or `py -3.14 -X utf8 "tools/Anti Revival Tools/backend/pipelines.py" publish spec.json`).
Uploads go to the GitHub release first and the VPS downloads them from there (the direct link from the owner's PC to the
VPS is slow); only changed files reach players.

## 6. Limits (honest)
- In-game friend lists / invites are not provided (Origin layer, not modified).
- Discord sign-in needs the client secret set in Tools; until then players see "Discord sign-in is not set up".
- Results are matched to a fixture when the two linked accounts finish an Online Friendly against each other from 15
  minutes before the scheduled time; a friendly played much later than the window still counts only if the fixture
  was not decided yet.
