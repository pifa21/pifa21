# Hosted test checklist

One evening's live checks on the self-hosted server, in order. Record **pass/fail**, the time (UTC) and what you saw
for each step, then share the times. The server's log (`state/logs/ultimateteam.log` in the `state` volume) keeps the
matching evidence, with credentials redacted. Skip a step whose prerequisite is missing, and say so.

Before starting:

- The panel tunnel is open (`vps-setup.md`, step 7; add `-i <key>` for a key file).
- Note which PRs were merged since the last test. A merge restarts the server; nobody should be playing during one.

| Step | Check | Result |
| --- | --- | --- |
| 1 | **Solo launch on the CI-built image.** `PIFA21Play.exe` → Check → Play. FUT opens to the hub with your club. | **Pass**, 2026-10-28 22:47 UTC, on `sha-a4bfcb2`, and again at 22:58 and 23:24. |
| 2 | **Hub basics.** Open the store, a pack, the transfer market search and Squad Battles; each screen loads. | **Pass** for the store, packs, quick sell and Squad Battles. Transfer market search not recorded. |
| 3 | **`/connect/token`** (only after the PR that accepts FIFA's query-string request is merged). FUT still opens as in step 1. Afterwards the log shows `AUTH EVIDENCE http POST /connect/token status=200`, plus any new requests that follow it. | **Pass**: 200 on every launch, followed by a new `GET /connect/tokeninfo` (200). About an hour into a session, `grant_type=refresh_token` gets 400, retried every 60 s. |
| 4 | **Custom card.** In the panel: Cards → a player → new card; change its type and rating, publish, grant it to your club. In FIFA: leave and re-enter FUT; check its name, card design, rating and face. | **Pass**, ~23:20: an 84 RM Flashback with an uploaded portrait shows in-game. The panel preview did not match the in-game layout. |
| 5 | **Scheduled promo** (only after one is scheduled in the panel). Its cards appear in packs during its window. | **Pass**, ~23:10: a standalone TOTW 1 rotation went live from the panel, and TOTW Benítez 84 was packed. Campaign drops can't be released early (7pm UK only). |
| 6 | **Two-player match.** A second player with their own launcher key launches too. Both search Division Rivals at the same time and play a full match. Note any lag, freezes or disconnects, and when they happened. | **Pass as online Friendlies**, 00:26–00:41: paired at once, relay 0 drops, about 35 ms, ≤0.07% loss, one short stall each, and smooth for both players. Division Rivals not played. Couch Play froze earlier (unimplemented squad list). |
| 7 | **After the match.** Both clubs show the result and rewards; reconnecting later works. | **Pass** for the Friendlies result: 1–0 and 0–1, no rewards, as configured. A solo Squad Battles win paid in full. Player A reconnected several times; player B's reconnect was not tested. |

Details and log evidence: [native-hosting-investigation.md](../native-hosting-investigation.md#hosted-evening-test-2026-10-2829).

Afterwards, Claude can read the log for each step:

- the `/connect/token` status;
- the `GAMEPLAY RELAY RELEASED` lines per player (stalls, `latencyMs`, `lossPct`);
- QoS probes;
- any errors.

It then updates `native-hosting-investigation.md` and `panel-web/test/game-acceptance.md`. With monitoring on, Grafana
(port 3000 through the tunnel) also shows the relay's latency, loss and stall graphs for the match.
