# Anti Grind platform: Discord, dashboard, friends, tournaments (owner request 2026-11-06)

Working plan and progress log. Kept in the project so the work survives long sessions.

## Decisions

- **No DRM components.** The game's own friends list, presence and invites come from the Origin layer (anadius64.dll,
  ItsAMe_Origin.dll, the FIFA 21 server's LSX responder). Those are license-emulation components; they are not modified
  or extended. In-game friend play goes through our own game servers: Online Friendlies matchmaking pairs mutual
  launcher friends (FIFA 21 `MatchmakingRegistry` friend hold, FIFA 20 `_PLAY_WITH`), and tournament fixtures pair
  only the two fixture players.
- **Hub service** (`services/hub`, Python 3 stdlib, SQLite WAL) on the VPS replaces `ar-downloads` on port 80: it keeps
  serving `/launcher/*` exactly as before (same log format: Launcher activity parses it) and adds:
  - `/api/*` (launcher, Discord session bearer token): Discord sign-in, profile, friends, tournaments, scheduling,
    notifications, direct-match history.
  - admin API on 127.0.0.1:18470 only (Anti Revival Tools via its SSH tunnel): tournaments, applications, fixtures,
    results, scheduling, Discord settings status, account links.
  - internal API on 127.0.0.1 (game servers): match started/ended events, fixture results.
  - scheduler thread: due notifications, 30-minute forfeit deadlines (server time, UTC).
- **Identity:** Discord user ↔ one account name (the account that already owns the clubs in both games). The owner
  links existing accounts to Discord users in Anti Revival Tools; a new Discord user gets a new account named after
  their Discord username. The launcher claims that account; it has no account picker any more.
- **Discord secrets** (client secret, bot token) live only in `/etc/antirevival/hub.env` (root:antirevival 640), set from
  Anti Revival Tools → Discord. Never in the repo, the launcher, logs or reports.
- **OAuth flow:** authorization code with a loopback redirect `http://127.0.0.1:47613/callback` (registered in the
  Discord Developer Portal); the launcher sends the code to the hub, which exchanges it with the secret.
- **Tournament types:** Friendly Competition (Online Friendlies, Classic Match rules) and Online Friendlies (a house-rule
  type the admin chooses). Formats: single-match knockout, two-match knockout, groups then knockout, league.
- **Notifications:** the launcher polls the hub; toast + sound when a match is due; de-duplicated by notification id
  (server-side ids, remembered locally); forfeits decided only by the hub (server clock).
- **Forfeits:** at scheduled time + 30 min with no result: the player who checked in (pressed Play for the fixture)
  wins by forfeit; neither checked in → double forfeit (both lose; admin can correct). Never applied when a result
  exists or the admin edited the fixture after scheduling.

## Progress

- [x] Anti Grind launcher name + AG logo published (4.0.6)
- [ ] Hub service + tests
- [ ] Deploy hub on VPS (replaces ar-downloads)
- [ ] Launcher: Discord sign-in, dashboard, rich presence, tournaments, friends, notifications
- [ ] Game servers: friends + fixture pairing + results (FIFA 21, FIFA 20)
- [ ] Anti Revival Tools: tournaments, Discord settings, account links
- [ ] End-to-end tests (4-team single knockout, scheduling, forfeits, restarts, concurrency)
- [ ] Discord Developer Portal configuration
- [ ] Release + guide
