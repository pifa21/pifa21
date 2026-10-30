# Panel TODO

Updated 2026-10-03. React has replaced the classic panel. This is the remaining
backlog, replacing the
[archived plans](archive/panel-plans/README.md).
Use [README.md](README.md) for setup and [CONTRIBUTION.MD](CONTRIBUTION.MD)
for development and verification requirements.

The existing navigation pages are implemented. That does not mean all content
has a dedicated editor or that browser/native acceptance is complete.
The requested additions are SBCs, Modes and their rewards (Champions, Rivals,
Squad Battles and Draft), and Objectives including Season Pass. These dedicated sections are
still to be built; the generic Rules editor does not complete that scope.

## 1. SBCs — requested

- [ ] Add a Content → SBCs page with searchable groups/sets and their challenges.
- [ ] Create and edit SBC groups and individual SBCs within them.
- [ ] Edit names, descriptions, categories, availability and repeatability where
  supported by the native client and server.
- [ ] Build a structured requirements editor: squad size, rating, chemistry,
  quality/rarity, league, nation, club and other requirements already supported
  by the server. New requirement types need backend/client evidence first.
- [ ] Configure individual and group-completion rewards, using the shared reward
  controls below.
- [ ] Preview requirements and rewards before staging.
- [ ] Stage, validate and publish through Changes, with conflict/history support.
- [ ] Disable/retire content without deleting club completion or reward history.

**Backend work:** the authored catalogue loads from
[SbcCatalog.cs](ultimateteam/server/src/Pifa21.UltimateTeam.Core/Catalog/SbcCatalog.cs)
and bundled `sbc.json`. The separate `rules/sbc.json` configures translation and
reward mappings; editing it does not create catalogue groups/challenges.
Add persistent catalogue editing and a content area integrated with the existing
snapshot/publication pipeline.

**Required first:** replace list-position-derived numeric IDs with persistent,
stable IDs while preserving the IDs of existing groups/challenges. Inserting,
reordering or retiring an SBC must not change the meaning of saved club progress.
Inspect saved submissions and completion references before designing the migration.

**Acceptance:** isolated fresh/upgrade tests preserve existing progress; a new
group and challenge can be staged/published; submissions validate requirements,
consume the correct items and award only as permitted by repeatability.
Verify display and completion in FIFA separately.

## 2. Modes and rewards — requested, design agreed 2026-10-03

Progress and evidence: [panel-update-status.md](panel-update-status.md).

Content → Modes: one tab per mode (Champions, Rivals, Squad Battles, Draft)
showing that mode's settings and its reward tables. Objectives and Season Pass
are section 3 and reuse the shared reward model and editor from here.

### Agreed design

- **One reward format** for every mode: coins, FC Points, XP and a list of
  lines. A line is a pack/pick or a player card, with a count, its own
  tradeable/untradeable choice and an optional grant source (`RewardSources`).
- **Each line's tradeability is what pays** (owner, 2026-10-03). Today Rivals,
  Champions and Squad Battles ignore the per-pack `untradeable` field and use
  only `rules/tradeability.json` (source switches, `packs` and `sourcePacks`
  overrides); Draft and objectives combine both. For migrated rewards the line
  decides alone, and the reward screens show the same value. Each migration
  writes the effective value the current rules produce
  (`Tradeability.Untradeable(source, pack)`), so payouts do not change.
  `tradeability.json` still governs grants outside the reward tables (store,
  picks, pity, gifts, match packs, the operator default). Developer Cards stay
  forced untradeable.
- **Player cards in rewards** (owner request, 2026-10-03): a line names a
  catalogue card (card key `resourceId:rating:rareflag`, as the panel's grant
  uses) and is delivered to New Items with the existing grant path
  (`BuildPlayer` + `MarkReward`, as `GrantCardAsync`). Refuse exclusive/grant-only
  cards (they exist once on the server). Decide and test what happens when New
  Items is full (the panel grant refuses above 100). SBC and objective screens
  already render item tiles (`awards/sbc-player`); whether the Champions, Rivals
  and Squad Battles prize screens and claims show and accept a player tile is
  **unconfirmed**. Enable card lines for a mode only after its FIFA check passes.
- **Rewards are relational tables**, not rules JSON: a shared reward table plus
  its pack lines, with a foreign key to `store_packs(pack_id)`, so a reward
  cannot name a missing pack and a pack a reward uses cannot be deleted. Rewards
  get stable ids for SBCs and objectives to reuse later.
- **Each mode keeps its own qualification structure** in its own tier table
  referencing rewards; one generic tier table would be mostly mode-specific columns:
  - Champions: ranks by wins (must cover 0..`maxMatches`, at most 12 client
    tiers), six Top bands that need `positionsNeedWins`, their places set by the
    Top players number (`seasons.json` `weekendLeague.topX`, 25); band sizing
    (`leaderboardBands`) was removed by migration 130. Per-Weekend-League `eventOverrides` were
    removed by migration 125 (no scheduling; owner accepted that test weekend
    2961's Rank 1 pays 541 instead of 540 if this deploys before it settles).
  - Rivals: division × rank (I–VI) × 1–4 alternative reward options, plus the
    one-off promotion reward per division.
  - Squad Battles: ranked Top-N tiers, then percentile or points tiers.
  - Draft: by wins, a **weighted list of fixed rewards**, one drawn per run;
    single-player keeps coin multipliers and the Legendary+ pack replacement.
- **Mode settings stay validated JSON** (weekly score, rank shares, schedules,
  entry costs, leaderboard band sizing), edited on the same Modes tab.
- **No scheduling.** A published edit changes the current values. Rivals,
  Champions and Squad Battles take rewards from the rules when a week/event
  settles, so an edit also applies to the week in progress and FIFA's prize
  screens show the new values at once (accepted 2026-10-03). Settled results
  keep the copy of the reward they stored.
- **Draft draw:** FIFA does not show Draft rewards, so the server may choose
  freely. Draw once from the run's seed when the run ends and store it with the
  run, as `pendingCoinReward` is stored today. Packs are currently recomputed
  from the rules at claim (`DraftService.PayRunAsync`); that must stop.
- Edits stage, validate and publish through Changes with history/revert, as
  relational pack edits do.

### Order — one mode at a time

1. [ ] Shared reward tables, content area and validation; shared React reward
   editor with pack/pick names and links. Champions moves first: migrate
   `champions_rewards.json` ranks and bands unchanged, switch
   Weekend League settlement and the hub prize display to the tables, remove the
   JSON reward section, add the Champions tab.
2. [x] Rivals: weekly division/rank options and promotion rewards (migration 131; Modes →
   Division Rivals). Browser and FIFA checks still to do (see panel-update-status.md).
3. [x] Squad Battles: six Top slots placed by the Top players number (`competition.boardSize`,
   like FUT Champions, owner 2026-10-03; no band sizing), twelve points tiers, per-line
   tradeability (migration 133; Modes → Squad Battles). Browser and FIFA checks still to do.
4. [ ] Draft: weighted reward choices and the run-end draw described above.

Each step: migration preserving every current value, payout reading the tables,
isolated fresh/upgrade tests, unchanged client wire output (Champions client tier
numbers, Rivals options, prize screens), browser review, then FIFA checks.

**Safeguards:** reject invalid counts and overlapping or incomplete rank ranges.
Settled results remain readable in their stored shape (Squad Battles stores
`{type, amount}` / `{type, packId, count}` awards). Preserve settled/claimed rewards
and prevent duplicate payouts. Champions reds (550/552/553) must remain restricted to
Champions rewards. Developer Cards remain untradeable. History entries holding the old
rules-JSON reward sections must not be revertible into a migrated mode.

**Other reward sources** (placement, match coins, SBC completion, welcome and
dated gifts) move onto the shared format with their own sections; do not create
two independent definitions for the same reward.

**Retire `rules/tradeability.json` (owner, 2026-10-03)** once everything has moved:
Champions, Rivals and store listings with their own choice no longer use it. Still
using it: Squad Battles, Draft, SBCs, objectives/Season Pass, gifts, Match Packs,
player picks, pity and guaranteed-inform grants, the panel grant's default checkbox,
and store listings without their own choice. Each needs its own tradeability (a
reward line, a listing, or a per-pack/per-feature setting) before the file and
`TradeabilityRules` are removed.

## 3. Objectives and Season Pass — first version built 2026-10-04 (see panel-update-status.md, step 7)

- [ ] Add a dedicated page for campaigns, objective groups and individual objectives.
- [ ] Edit titles, targets, tracked statistics, XP and individual/group rewards.
- [ ] Include a Season Pass editor for Season Progress levels, XP thresholds
  and reward choices.
- [ ] Include welcome objectives and dated gifts already supported by the backend.
- [ ] Stage and publish through Changes using existing objective rules where suitable.
- [ ] Add server safeguards before exposing creation/removal: stable IDs,
  no reuse of retired identities, preserved claim history and supported stat names.
- [ ] Warn about retroactive completion and changed targets: counters currently
  accumulate over club progress, rather than automatically starting at creation.

The generic Rules page can edit objective data today. A dedicated editor and
these creation/impact safeguards remain to be built. Season Pass here means
FIFA's Season Progress XP/reward track within objectives, rather than a new
gameplay mode.

## 4. Other content editors — candidates, scope not yet agreed

These are possible later additions, not requirements to build immediately:

### Managers / staff

- [ ] Browse/search managers with portraits and nationality/league filters.
- [ ] Edit supported manager metadata, such as league, nationality and rarity.
- [ ] Configure pack availability and selection weights.
- [ ] Preview and grant a manager to a club, with tradeability controls.
- [ ] Support catalogue additions only with verified native IDs and metadata.

### Consumables

- [ ] Browse supported healing cards, chemistry styles and position modifiers.
- [ ] Show item effects, rarity, quality and pack eligibility clearly.
- [ ] Configure pack availability and selection weights. For example, make
  Hunter and Shadow rarer than other chemistry styles.
- [ ] Preview and grant consumables to a club, with quantity/tradeability controls.
- [ ] Validate changes against the native item contract and application behavior.
  Contracts/fitness removal is intentional; do not reintroduce them. Loan match
  limits remain separate from removed contract consumables.

### Club customisation

- [ ] Browse/search kits, badges, balls, stadiums and supported stadium items,
  with image previews and club/league filters where applicable.
- [ ] Enable/disable items in packs and configure selection weights.
- [ ] Preview and grant an item to a club, with tradeability controls.
- [ ] Edit supported catalogue metadata and import new items only with verified
  native metadata and the required assets.
- [ ] Preserve owned copies and equipped items when removing pack availability.

### Other candidates

- [ ] Mode configuration: structured controls for entry costs, schedules, rank
  thresholds, Squad Battles opponents and Draft selection weights. Keep these
  distinct from reward payouts; generic Rules already exposes underlying values.
- [x] Broader promo management: create reusable groups and add/remove existing
  native card versions, including draft scheduling (2026-10-07).
- [ ] Chemistry/stadium gameplay tuning only if there is a concrete need.

Audit catalogue storage, native metadata and live snapshot consumers before
promising these as frontend-only additions.

## 5. Complete existing panel review

### Deferred: refresh published cards inside FIFA

- [ ] Investigate a safe refresh of cards already loaded in a squad after panel
  publication, without removing cards or altering saved squad lineups.
- [ ] Investigate refreshing card images without leaving Ultimate Team.
- [ ] Show publication guidance explaining that squad cards and images may
  require leaving and re-entering Ultimate Team.

**Observed in game (2026-10-01):** club-only cards refresh rating, stats and card
type after editing, but their images require leaving and re-entering FUT. Cards
already in a squad also require FUT re-entry for their edits to appear. Fresh
server squad responses already contain published stats, as verified by an
isolated regression; the loaded client state still needs to refresh.

**Future investigation:** the existing Blaze `UserUpdated` notification is a
candidate to test, not a verified squad-refresh mechanism. Check whether FIFA
requests fresh squad data and actually updates the displayed cards after it.
The pre-match attribute-version handshake handles outdated stat records; it
does not establish refresh support for card types or images. Keep this work
deferred and retain FUT re-entry as the current workaround.

- [ ] Test Stop while startup is pending and after services are ready. Confirm
  startup stays cancelled and the launcher shows stopped services. Also verify
  direct FIFA launch with replacement LSX; no live launch was run for this fix.
- [ ] Retest recent Access, Matchmaking and Logs alignment fixes in the browser.
- [ ] Review packs and pack odds v3 (docs/pack-odds-v3.md, migration 119) in the browser and
  in FIFA. Browser: create a pack and a pick (unassigned, pack art, odds filled from the
  template), the usage filters (Store + Rewards, Store, Rewards, Unassigned), Grant only, the
  upgraded row on silver/bronze packs, a view-only pack, deleting an unused former reward pack,
  the lineup refusing an unpriced pack, the Events odds step after staging an event, and old
  `#/packs/store`, `#/packs/reward`, `#/packs/picks` and `#/store` addresses. FIFA: a new pack's
  tile shows its chosen art in the store and My Packs; bronze/silver store packs can now give
  TOTW and upgraded specials; reward packs open with their new odds; a former reward pack added
  to the lineup can be bought. None of this has been checked in game yet.
- [ ] Retest pack odds controls: only current event/icon categories and explicitly
  selected promos appear; unavailable saved odds remain visible in a warning.
  Special player requirements now use one control (none, minimum count, all).
  Player packs clear legacy manager/chemistry replacement chances when staged.
  Category odds always show, with Icon/TOTW labels and separate inputs for other
  selected promos. Totals above 100% block staging and preview. Eighteen focused
  UI tests and the panel build passed on 2026-10-01. For the event
  empty-pool test use TOTW 100% plus All players special; category odds alone can
  fall back to a standard rare when the selected category is empty.
- [ ] Test store purchase limits in FIFA: stage/publish a limit of 3, check the
  remaining count displays 3 → 2 → 1 and the tile disappears after purchase 3.
  Verify reopening the store and restarting preserves usage, another club has
  its own allowance, and a gifted copy still opens after exhausting the limit.
  Zero restores unlimited purchases; limits are lifetime per club/pack and count
  purchases made since migration 105, including purchases while unlimited.
  PARTIAL — maintainer confirmed enforcement works on 2026-10-01, but the count
  did not display, including after the availability-field correction. The
  maintainer's 2026-10-01 18:39 screenshot confirmed `Packs Remaining:` displays
  after adding the promo/quantity sale classification, but also exposed a bogus
  community limit. Per-club tiles now advertise no finite global stock. The
  maintainer subsequently confirmed both exclusive limit modes display
  `Packs Remaining:` correctly, without the extra community label. Remaining
  checks above cover the countdown, exhaustion, persistence and club isolation.
- [ ] Test community store allowances: stage/publish a community limit, confirm
  the per-club limit is cleared, and verify stock is shared by clubs, persists
  across restarts, and cannot oversell the last pack. Gifts/rewards and failed
  draws/payments must not consume stock. Native display passed the maintainer's
  game test on 2026-10-01: this mode also uses `Packs Remaining:`. Cross-club
  enforcement and persistence still need live confirmation. Migration 107 adds the shared counter;
  its counts start at that migration and are retained when changing limit mode.
- [ ] Add limited-time store packs: editable start/end dates, server enforcement
  at listing and purchase, and FIFA's native expiry countdown. Keep time windows
  independent from each club's purchase allowance and preserve already-owned packs.
- [ ] Add preview packs matching FIFA 21's native store flow: preview contents
  without charging or granting them, persist the preview and cooldown per club,
  and purchase exactly the previewed contents once. Verify preview artwork,
  buttons, expiry and replay/payment handling in FIFA before enabling them.
- [ ] Verify configured FIFA Points prices display and a Points purchase debits
  exactly the configured amount. Migration 106 enables the shared Points
  purchasing rule (store and Draft); it adds no Points or daily Points grants.
- [ ] Review each existing page against the
  [browser checklist](ultimateteam/panel-web/README.md#browser-review), recording
  acceptance and any failures separately from automated test results.
- [ ] Verify live editing end to end in an isolated database: stage, validate,
  publish, history/revert, conflicts, external SQL warning and explicit reload.
- [ ] Review Players → Overview → Reset club in the disposable panel database,
  then verify that the player repeats the full onboarding flow in FIFA. Keep
  browser, isolated API and native-game evidence separate.
- [ ] Review migration 120 desirable-card controls in the temporary panel: mark,
  change the reduction, unmark, move buckets, publish and revert. Confirm Gold
  Common has no desirability controls, then check pack opening in FIFA separately.
- [ ] Retest Season Progress level redemption in FIFA: compare coins/My Packs
  before and after a repeat claim and after re-entering UT. A reproduced concurrent
  progress update could erase saved claims; updates now lock before reading state.
  The reported repeat animation versus actual duplicate payout remains unconfirmed.
- [ ] Guard unsaved editor drafts when navigating through shared navigation.
- [ ] Verify recent migrations on fresh/upgrade test databases and confirm the
  rebuilt review runtime uses the expected build before checking their UI effects.
- [x] Fix the stale offline pack scenario: `PacksAndCustomisationRoutesUseRelationalPacks`
  passed on 2026-10-02 using a synthetic test pack; consumable assertions match
  migration 116's tradeable stacks. Removed testing packs remain absent from production.
- [x] Run the full regression suite before the next code commit: 953 tests,
  921 passed / 32 failed on 2026-10-02. Corrected retired-pack fixtures, historical
  migration replays, duplicate-card counts and published Pro-card expectations.
  Focused rechecks: 61 passed / 3 failed, then all final three corrections passed
  (39 seconds). Every original full-suite failure now passes in focused rechecks;
  the full suite was not rerun after these test-only corrections.
  See `outputs/verification/merge-develop-20261002/` for TRX results.
- [ ] Record refresh behavior for new content features; existing card/squad refresh
  limits are documented above and in the game acceptance record.

### Recorded acceptance

The completed local FIFA checklist is in [game acceptance](ultimateteam/panel-web/test/game-acceptance.md).
It covers grants, picks, card editing/creation, store edits, event availability,
history/revert and persistence. Store-limit display passed for both modes; broader
shared-stock tests remain above. Do not repeat these tests just to regenerate a log.

### React replacement: remaining release checks

- [ ] After rebuilding/restarting, review the React panel at `/panel/`, including
  an old `/panel/next/` bookmark and desktop/narrow navigation.
- [ ] Check private SSH access and the real panel hub framing path. The server's
  frame-denying headers remain; tunnel access alone does not prove iframe support.

## 6. Gameplay content — requested 2026-10-28, scope not yet agreed

### Many random Squad Battles squads

Today (`rules/squad_battles.json`): four generated CPU opponents a day, one per entry in `opponents` ("Local Rovers"
80/AMATEUR to "Local Legends" 90/WORLDCLASS), all in `f442`, with one badge (`opponentBadgeAssetId`) and the installed
kits in `opponentKits`; `sqbt_totw.json` adds the weekly featured squads. Players are drawn from cards rated
`candidateMinRating` and up.

- [x] Generate a large daily pool of opponents (built 2026-10-29). FIFA 21 shows four opponents at a time
      (`sets.squadsPerSet`; CardsDLL hard-codes four), drawn from the other real clubs, so the pool is what fills a slot
      the real clubs cannot: on this server, nearly every slot. Before, that fallback was always the four `opponents`
      presets with players fixed for the day, so a refresh with no other clubs brought back the same four squads. Now
      `pool` holds `squadsPerDay` (60) generated squads, the same for every club on a UTC day, with targets spread from
      72 to 90; each bucket (Easy, Medium, Hard) takes its third. Each squad has its own name, formation and theme, and
      chemistry from FIFA's own model; the difficulty shown is still the bucket's label (`sets.bucketLabels`), and the
      player still picks the difficulty played. A set avoids pool squads faced this week (`facedMemory`), so each
      refresh brings four new ones. `squadsPerDay` 0 restores the presets. Draft's opponents and the presets' other uses
      are unchanged.
- [x] Vary formations and squad themes (built 2026-10-29): twelve formations, in Draft's slot order (FIFA's own,
      cards_ng_db), with the bench from `slotPositions` 11-22; themes one league (45%), one nation (30%) or mixed (25%).
      A themed squad fills every slot it can from its anchor card's league or nation. No promo theme: generated squads
      use only base cards, because promo ids make the pre-match flow wait forever on unavailable player heads.
      The old generated 4-4-2 (`slotPositions`) put LB, LM first where FIFA's f442 slot order has RB, RM (chemistry.json:
      GK, RB, RCB, LCB, LB, RM, RCM, LCM, LM, RS, LS), so preset opponents fielded their full-backs and wide players on the
      wrong sides. Fixed 2026-10-29 (migration 185, which swaps the rows only while all eight hold the old defaults). Not
      checked in FIFA.
- [x] How many opponents the Squad Battles screen lists: four (`_setsComment`; CardsDLL hard-codes four). The pool's
      size only decides how many different squads a week can bring.
- [ ] Play a pool squad in FIFA: check a non-4-4-2 formation loads and plays, a themed squad's players sit in their
      positions, and the tile's chemistry matches what FIFA shows.
- [ ] Find which badges and kits an opponent can show besides the current single badge and installed kits; use only
      native IDs the client renders.
- [ ] Keep rewards and the weekly rank calculation working with the larger pool (scoring is unchanged: it reads the
      tile's rating and chemistry; the existing competition tests pass); add a panel control for pool size and themes.
      The values are ordinary `squad_battles.json` rules rows, so the panel's rules editor can change them already; no
      dedicated control yet.

### Transfer market emulation

Today (`rules/market.json`): a real shared market (one market for every player) with price bounds, bid steps, a 5%
seller tax and an AI Market Maker that lists cards at a fair value. The AI is off by default (`aiListings.target` 0),
and is off on the hosted server (checked 2026-10-28), so the market holds only what players list.

**Owner goals (2026-10-28):**

- **Size:** at least **100,000 active listings** at any time.
- **Coverage:** no missing cards. Any card a player searches for should usually have listings.
- **Variance:** prices spread around a card's value, not one fixed price per card.
- **Bid wars:** AI bidders compete on auctions, including outbidding each other and players near the end.
- **Promos follow the schedule:** a promo's cards reach the market when it first goes live and stay after it ends
  (example below).

**D2 and D7 revised for the AI seller (owner, 2026-10-28).** The AI may list cards above the old `maxRatingSchedule`
ceiling (D7: 84, then 83), special cards and competition base cards (D2: 47/48/52/53). It still never lists grant-only,
Pro, custom or reward-only cards. Update the `market.json` comments, the AI seller's filters and its tests together
when this is built. Pack odds and player listings are unaffected.

**Promo cards on the market (owner, 2026-10-28):**

- **Before a promo first goes live:** its cards are never listed. A promo that is never scheduled never appears.
- **While it is live:** its cards are listed at a premium over their value. The premium shrinks as the promo's window
  goes on.
- **After it ends:** its cards stay on the market at their settled price. Later promos add to the market rather than
  replacing earlier ones.

Example: promo 1 live means promo 1 cards are listed at a falling premium. Then promo 2 goes live and promo 1 ends:
cards from both are listed, promo 2 at its premium and promo 1 at its settled price.

- The live window is the promo's event or drop (`promo_events`, Schedule → campaigns and rotations), the same windows
  that control pack availability (`PromoAvailability`).
- Still to decide: the launch premium per tier (rating, promo type) and how listing counts for a promo change over its
  life.

**Promo price curve (owner, 2026-10-28):** the owner shared a FIFA 21 price-history chart for one promo card
(Rulebreakers Alex Teixeira, 30 Oct 2020 to 21 Sep 2021) and said it is the common shape for promo cards, but the fall to
the floor should be a bit faster here. Readings from the chart (estimates, linear axis assumed, one card):

| Days since release | Price | Premium above the floor |
| --- | --- | --- |
| 0 | ~412,500 | 100% |
| ~50 | ~173,000 | ~40% |
| ~100 | ~75,000 | ~15% |
| ~150 | ~40,000 | ~6.5% |
| ~200+ | ~14,000–19,000 (floor ~14,188) | ~0% |

- **Shape:** `price = floor + (launch − floor) × 2^(−days / halfLife)`, counted from the day the promo first went live.
  The chart's half-life is about 38 days (the premium falls about 60% every 50 days), at the floor by about six months.
- **Faster here:** proposed default half-life 25 days, so the premium is about 6% after 100 days and at the floor in
  about four months. Keep it a `market.json` setting.
- **It keeps falling after the promo ends.** Rulebreakers was live for about a week, but the chart falls for months. The
  window decides when cards first appear; the curve runs from that day, not across the window.
- **Not smooth:** a first-week dip, a later rebound and a small end-of-season rise. Per-listing variance and bid wars
  should give similar wiggles on top of the curve.
- This card launched at about 29× its floor. Launch multiples differ by card type; see the summary below.

**A base gold card (gold Vlašić, owner's chart, 2026-10-28)** barely moves. Readings (estimates, linear axis from 0
to 8,084, 30 Sep 2020 to 21 Sep 2021):

| Period | Price |
| --- | --- |
| 30 Sep (web app opens) | ~1,100–1,900 |
| about a week later (game release) | one spike to ~8,000, gone within days |
| October to March | flat, ~700–900 |
| April to July | slow rise with noise, ~800–1,500 |
| late July to early September | ~1,500–2,800 |
| mid-September | back to ~600 |

- After launch week, base golds sit near a steady value with day-to-day noise of a few hundred coins. That noise is
  what per-listing variance should give.
- The launch spike came from the game's release: many new players, few cards opened yet. This server has no such
  week, except maybe a fresh hosted launch, so skip it.
- The late-season rise is small, about 2×. It fits the same rating-demand idea as the TOTW chart (inferred).

**A base Icon (base Icon Nakata, owner's chart, 2026-10-28)** holds its price at first, then decays. Readings
(estimates, linear axis from 0 to 306,946, 30 Sep 2020 to 21 Sep 2021):

| Period | Price |
| --- | --- |
| 30 Sep to mid-November | flat, ~270,000–300,000 |
| early December | ~220,000 |
| 8 January | ~165,000 |
| February to early March | ~150,000 |
| 18 April | ~90,000 |
| May to September | flat, ~75,000–90,000, with short spikes to ~125,000 |
| mid-September | ~150,000 |

- About seven weeks with no fall, then the same decay as the promo cards: the premium over the ~75,000 floor halves
  roughly every 40 days from mid-November. It launched at about 4× its floor.
- Inferred: early Icon supply was low (few packs or SBCs), so the price held until supply caught up. Here, an Icon tier
  goes live with its rotation (`PromoAvailability`), so the hold, if kept, should count from the rotation's start.
- The short summer spikes and the September rise are probably demand events (SBCs, end of season); variance and bid
  wars can stand in for them.

**Summary of the five charts (estimates, one card each):**

| Card type | Example | Shape | Start vs floor | Pace |
| --- | --- | --- | --- | --- |
| Promo, mid-range | Rulebreakers Teixeira | Falls from launch to a floor | ~29× | Half-life ~38 days (proposed 25 here) |
| Promo, top-end | TOTY Messi | Same fall, in steps | Unknown (chart starts late) | Half-life ~40–45 days |
| Icon | base Icon Nakata | Holds ~7 weeks, then falls | ~4× | Half-life ~40 days after the hold |
| TOTW | Højbjerg | Starts low, follows rating demand, peaks in March | ~0.2× of its peak | Season-wide |
| Base gold | Vlašić | Flat with noise, small late rise | ~1× | Season-wide |

**Meta matters more than rating (owner, 2026-10-28).** Icon prices depended on which cards were "meta" (good to play
with in-game), not on OVR: Keane and Nakata fell lower than other Icons with lower ratings. The same likely holds for
every card type. So a card's value needs a demand factor of its own, not just its rating and card type:

- **Default:** a meta score computed from the card's own stats (for example pace, dribbling, skill moves, weak foot,
  work rates, height and strength for defenders), weighted by position. Not designed yet.
- **Owner override:** a per-card multiplier set in the panel, so a card can be pushed up or down by hand.
- Do not import prices scraped from FUT sites as card values; the charts here only calibrate shapes.

Every falling card type halves at roughly the same pace (38–45 days), so one half-life setting fits all of them. The
owner wants it faster; 25 days is the proposed default. Still open: the launch multiple per type, the Icon hold
length, and the season-wide rating index for TOTW and base golds.

**A top-end promo card (TOTY Messi, owner's chart, 2026-10-28)** fits the same decay family. The chart only starts on
7 May 2021, months after TOTY's January release, so it shows the tail, not the launch. Readings (estimates, linear axis
from 266,119 to 5,154,500):

| Date | Price |
| --- | --- |
| 7 May (chart start) | ~5,150,000 |
| ~12 May | ~4,100,000 |
| 27 May | ~3,000,000 |
| 16 June | ~2,300,000 |
| 6 July | ~1,700,000 |
| 26 July | ~1,200,000 |
| 15 August | ~650,000 |
| early September | ~530,000, then ~270,000 at the low, ending near 330,000 |

- A steep first week (about −20%), then the price halves roughly every 40–45 days, close to the Rulebreakers chart.
- The fall comes in steps (late July, mid-August, early September) rather than a smooth line. Inferred: new content
  releases push older cards down. The early-September low is probably the end-of-season sell-off before the next
  FIFA, which this server has no reason to copy.

**TOTW cards follow a different shape (owner's chart, 2026-10-28).** The owner shared the chart for TOTW Højbjerg
(25 Nov 2020 to 21 Sep 2021). It rises rather than falls. Readings (estimates, linear axis from 0 to 67,929):

| Date | Price |
| --- | --- |
| 25 Nov (release) | ~12,000–14,000 |
| 14 Jan | ~30,000 |
| 5 Mar | ~45,000 |
| mid-March (peak) | ~68,000 |
| late May | ~19,000–25,000 |
| June to September | ~20,000–35,000, ending near 32,000 |

The chart drops to 0 several times in June and July; read those as gaps in the price data, not real prices.

- **Inferred, not confirmed from data:** a TOTW card is cheapest while its week is in packs, then gets scarcer once the
  week ends. Its price then tracks demand for its rating (SBC fodder), which peaked in March and fell back by May.
- **For the AI seller:** list a TOTW card near its rating's value at release, then follow a season-wide price index
  per rating band rather than the promo decay curve. Shaping that index (when it peaks, and how far) is still open.

**Scale (design decision first):** today every AI listing is a stored `market_listings` row, capped by `maxTarget`
(5,000) and topped up by at most 250 every 30 s.

- At that rate, 100,000 rows take over 3 hours to fill.
- With 30-minute to 6-hour durations, about 10 listings a second must be replaced, on a 2-vCPU, 4 GB VPS.

Options:

- **(a) Stored AI listings:** raise the caps and batch the writes, then measure database load, search latency and
  backup size on the VPS.
- **(b) Virtual AI listings:** generated at search time from a seed and the card's value, stored only once a player
  bids, buys or watches. 100,000+ costs no rows, but search, paging, bid history and expiry must stay consistent between
  requests.

Prototype the cheaper one and measure before choosing.

**Search cost (read from the code 2026-10-28, not measured):** `market.search.page` in
`RelationalMarketRepository` counts every matching listing (`count(*) OVER()`) and joins `market_player_snapshots`
and `market_item_snapshots` before paging. Each stored listing is three rows, one holding the item's JSON. With
100,000 stored listings, an unfiltered search counts and joins about 100,000 rows each time, so (a) also needs a
capped or estimated total and a search that pages before joining the snapshots.

**Prototype measured (2026-10-29, on the VPS and on this PC).** `MarketScaleScenario` (tests/Performance) builds both
options in a throwaway database. Run it with the performance tool:
`dotnet run --project ultimateteam/server/tools/Pifa21.UltimateTeam.Performance -c Release -- --market-scale 100000 --samples 30 --output <new folder>`.
It uses 100,000 listings over the 14,759 cards the revised D2/D7 allows (every tradeable card except grant-only, Pro and
custom; the promo rule is not applied yet). Correction (2026-10-29): its filter also kept only ids under
`ResourceRevisionSize`, which leaves out nearly every special and competition card (5,249 of 5,452 specials carry a
revision id), so it measured base cards only; the AI seller now tells custom cards apart by their rarity instead. Each card has at least 2 listings, with more for gold and special cards, as
a placeholder.

- **VPS:** the published Linux build in a `postgres:18` container on the VPS: no network, 2 CPUs, 1.5 GB, its own
  temporary cluster on PostgreSQL's default settings (the live database has 1.25 GB `shared_buffers`). The live server
  was idle; the container and its files were removed afterwards.
- **PC:** the 16-thread Windows development PC.

The VPS's cores (AMD EPYC 9V45) are as fast as the PC's for these single queries. Times are p50, VPS first, then PC:

| | (a) Stored, as built today | (a) Stored, paged query | (b) Virtual |
| --- | --- | --- | --- |
| Unfiltered search, first page or page 21 | 83 / 104 ms (p95 126–135 / 107–134) | 0.8–1.6 / 3.6–4.5 ms | 4.2–5.7 / 4.5–6.2 ms |
| Gold, or gold with Buy Now ≤ 5,000 | 31 / 32–35 ms | 1.2–1.3 / 4 ms | 1.3 / 1.3 ms |
| Gold, one league, ST (565 matches) | 31 / 32 ms | 27 / 52 ms: no index fits | 0.1 / 0.1 ms |
| One card (24 listings) | 13 / 14 ms | 23 / 27 ms: no index on `asset_id` | 0.03 / 0.03 ms |
| Specials | 28 / 28 ms | 3.9 / 7 ms | 0.2 / 0.2 ms |
| Listings stored | 100,000 (83 MiB, 874 B each) | same | none until a player acts on one |
| Writing listings | 1,300 / 1,900 a second through today's AI insert; 6,300 / 6,900 set-based | same | none |
| Turnover (11.7 listings end and are replaced every second) | 0.34 ms of database time per listing, about 4 ms a second, on both | same | none |
| 1,000,000 listings, unfiltered | not run | not run | 36 / 40 ms |

- Route times include the whole response: filters, snapshot hydration and the rendered page; a search that finds
  nothing still takes about 12 ms on both. The paged query is the database's planning plus execution time for a capped
  count (1,000) and a 21-row page, without the snapshot joins. Measured from the client, it took 4.6–8 ms on the VPS
  (Linux), but about 25 ms more on the PC (Windows), every command, outside the database. Virtual times are the
  generator only; building and converting the page's 21 items adds about 0.3 ms.
- On the PC, some route and paged samples took about 100 ms longer than the rest (p95), on different searches each run;
  the query plans run in about 1 ms, so not in the database. On the VPS only the two unfiltered route searches show a
  tail (p95 126–135 ms against 83 ms p50). Not explained yet.
- The hub's count of active listings takes 17 ms on the VPS; it is cached for 5 s (`activeCountCacheMilliseconds`).
- **Finished AI listings are never deleted** (only migration 111 removed them): at 100,000 listings that is 1.1 million
  finished rows, about 0.82 GiB, a day, kept in every backup. (a) needs a purge of finished AI rows nobody watched or won.
- Virtual listings stay consistent, on both machines: the same search at the same moment gives the same page, and 30
  minutes later all 54,293 listings still live had kept their trade ids and prices, and none that had ended was still
  listed. Not built: copying a virtual listing into `market_listings` when a player bids, buys or watches it, and the
  trade status, bid, watchlist and expiry paths reading virtual ids.

**Recommendation: (a), stored listings.** The VPS measurement agrees with the PC. As built, the unfiltered search takes
83 ms at 100,000 listings. The paged query brings the common searches to 1–4 ms, and the narrow searches it does not
yet cover (one league and position, one card) need indexes. With those and a purge, stored listings are fast enough,
and bids, Buy Now, the watchlist, expiry and bid wars already work on stored rows. (b) is faster and stores nothing,
but every trade path would need to handle trade ids that are not in the database yet. That is new behaviour on the
wire, where FIFA has already caught several of our trade bugs. Also, a buyer's copy takes the id
`FirstMarketItemId + tradeId` (950 billion upward, with vanity items from 970 billion), so virtual trade ids would have
to fit that 20-billion range; the prototype's ids (near 2^50) do not. Keep (b) in mind if the market ever needs
millions of listings.

- [x] Revise D2/D7 for the AI seller (owner, 2026-10-28; see above).
- [x] Define the listable card set under the revised D2/D7 and the promo rule, and per-card listing counts (more for
      common searches, at least a few for every listable card). Built 2026-10-29 (migration 186): every tradeable card of
      `aiListings.rareflags`, now 0, 1, 47, 48, 52, 53 (base and competition base cards), at any rating (the
      `maxRatingSchedule` ceiling is removed), and any other special card once its promo has first gone live (the
      earliest enabled event holding it, or an Icon tier's earliest rotation; the default Icon tier always), staying after
      it ends. Never grant-only, Pro, custom (the WeFUT Icon Moments rarity, 84) or reward-only. Counts follow
      `aiListings.listingWeights`, drawn with repeats: bronze 1, silver 1 (from 65), gold 2 (from 75), gold rare 3,
      special 2. These weights are defaults chosen when building it; "common searches" is only approximated by kind.
- [x] Promo price shape: exponential fall to a floor from the day a promo first goes live, half-life about 25 days
      (owner, 2026-10-28; see above).
- [x] Promo pricing: launch premium per tier, read from the same schedule as pack availability (built 2026-10-29 with
      the defaults the owner accepted that day, `market.json promoPricing`): a promo card's value is its settled value times
      a launch premium that halves every 25 days from the day its promo first went live. Launch multiples: 4 for a
      standard promo, 8 for top-end (`team_of_the_year`, `toty_12th_man`, `ultimate_tots`), 1.5 for TOTW (`totw_*`), and 4
      for an Icon tier after a 49-day hold. The AI seller's prices, the AI bidders' ceilings and the AI buyers' value all
      use it; the price bounds still cap it. Still open: listing counts over a promo's life (constant for now), a meta
      score per card, and the TOTW and base-gold season-wide rating index.
- [x] Choose (a) or (b): (a), stored listings (owner, 2026-10-29). Listings are real rows that a player can watch,
      bid on and come back to while saving up coins.
- [x] Varied AI listing lengths and a ceiling of 200,000 (owner, 2026-10-29; built 2026-10-29, migration 182). The
      server is mostly one player, who needs a card to still be listed after saving up for it; before, the AI seller
      picked 30 minutes, 1, 2 or 6 hours with equal odds, so every AI listing was gone within 6 hours. Now
      `aiListings.durations` draws FUT's own lengths by weight (1 h 30%, 3 h 20%, 6 h 15%, 12 h 15%, 1 day 15%, 3 days
      5%): of the listings live at once, about 22% end within 3 hours and about 22% have more than a day left, and a new
      listing lasts 10.8 hours on average. (The mix first written here, 1 h 46% down to 3 days 1.6%, described the
      share of live listings by length, not by time left; by time left it gave 36% and 13%.)
      `maxTarget` is 200,000 and `maxPerTopUp` 350 a pass, which holds about 450,000 at that mean, so the ceiling binds;
      steady turnover at 200,000 is about 5 listings a second. With a steady listing rate the live count hardly moves,
      so it sits at the target. The target itself: migration 182 raises a switched-on AI market (target above 0) to
      200,000; one switched off stays off, and the bundled default stays 0. Filling from empty takes about 4.8 hours.
- [x] Stored-market search (built 2026-10-29, migration 182): `market.search.page` counts matches only up to
      `listings.searchTotalLimit` (1,000, or one past the page), lets the page and the count stop early (`NOT
      MATERIALIZED`), and joins the snapshots only for a position filter. New partial indexes on active listings: league,
      nation and club (each with end time), asset id and resource id. `aiListings.purgeAfterSeconds` (1 hour) and
      `purgePerPass` (2,000): maintenance deletes finished AI listings nobody bid on or watches; sold ones stay.
      Measured on this PC at 200,000 through the real route (`--market-scale 200000 --samples 20`, p50 / p95): no filter
      4.1–4.7 / 6–7 ms (253 ms before), gold 3.2 / 4 ms (67), one card 1.3 / 2 ms (26), specials 4.2 / 18 ms, gold
      nation with a bid floor 3.6 / 39 ms, gold one league ST 30 / 82 ms (49; the position filter still reads the
      snapshots). 189 MiB stored, 992 B a listing with the new indexes; finished rows kept for the purge's hour about
      17 MiB. Not run on the VPS at 200,000.
- [x] Price variance (built 2026-10-29): start and Buy Now prices drawn per listing around `fairValue`, with occasional
      bargains and overpriced listings; the price bounds (`priceBounds`) still apply. Most listings keep the old factors
      (start 0.72–0.90, Buy Now 1.05–1.35 of the value); `aiListings.priceOutliers` adds bargains (5%: start 0.55–0.75,
      Buy Now 0.80–0.95) and overpriced listings (8%: start 0.95–1.25, Buy Now 1.6–2.5). These shares are defaults chosen
      when building it, not owner decisions. A bargain still never pays back through quick sell: the bounds' minimum sits
      above each card's quick sell value, checked for every base and TOTW card by `EconomyInvariantTests`. Below gold,
      the bounds often sit above a card's value, so cheap cards show little of the spread.
- [x] Bid wars: AI bidders that raise by `bidIncrements` with rising activity near expiry, bid against players, and
      respect `bidExtensionSeconds`; an outbid player must get FIFA's normal outbid state (built 2026-10-29, migration
      183). `aiBidders` in `market.json`: 35% of AI listings draw bidders, fixed per listing by its trade id, with a
      ceiling of 0.85 to 1.1 times the card's value and always below its Buy Now. In a listing's last 10 minutes each
      maintenance pass (30 s) places the next bid step with a chance rising from 0 to 50% at the end, 40% of that when an
      AI bidder already leads, so AI bidders answer each other too. Each AI bid leaves at least `bidExtensionSeconds` plus one
      maintenance interval on the clock (with only the extension, the listing ended before the next pass could answer). Only AI listings draw them, so no coins are created: an AI bid is stored with no bidding
      club (migration 183 allows that on AI listings only) and holds no coins; the player it outbids gets their bid back
      and the watchlist's outbid state and count; a player answering it pays only their own bid. An AI-won listing ends
      expired and is purged like an unbid one once unwatched. These values are defaults chosen when building it, not
      owner decisions. Not checked in FIFA: how the outbid state and a lost auction look in the client.
- [x] AI buyers for player listings priced near value, so players can sell; bound coin creation, since AI sellers
      receive nothing but AI buyers pay players (built 2026-10-29, migration 184; **off until the owner sets
      `aiBuyers.dailyCoinCap`**). They buy a player's listing at Buy Now once it has been up 3 minutes, when that price is
      at most the card's value: at or below 0.85 of it a listing sells with a 60% chance each hour, falling to none at
      1.0. The seller receives the price less the tax from no club, so these are the coins the market creates:
      `dailyCoinCap` a UTC day across the server and `clubDailyCoinCap` (100,000) to one club. The card leaves the game and
      a player's bid on it is refunded; the trade is logged with no buyer (migration 184), Market log names it "AI buyer"
      and never flags it as a coin transfer, and its AI seller section shows the coins created. Open for the owner: the
      two caps, and whether 0.85-1.0 of value is the right band. Players could farm coins by opening packs and listing
      every card at value, which is why the caps exist; quick sell pays far less.
- [ ] Price movement: let fair values follow real sales and promo timing instead of a fixed table.
- [x] Panel: AI listing count, bids, coins created and destroyed, and an off switch, in the existing market log (built
      2026-10-29). Market log's AI seller section (`GET`/`POST market-log/ai`) shows its active listings, those with a bid,
      the bidding clubs and coins held in bids, and over the period the coins paid to AI sellers plus the tax on player
      sales (coins removed). Coins created reads 0: nothing on the market pays out coins yet, until AI buyers. The switch
      saves `aiListings.target` live, like any rules save (a Changes history entry); switching off can also end every AI
      listing nobody has bid on, while listings with a bid run on and settle. The server's
      `ULTIMATETEAM21_MARKET_TARGET` setting, when set, wins over the rule, so the panel then shows it and refuses the
      switch. Not checked in the browser against the VPS.
- [ ] Test with a disposable club and an isolated database first; the economy affects every player.

## Suggested implementation order

1. Shared reward tables, validation and editor, with Champions as the first mode
   (section 2).
2. Remaining modes one at a time: Rivals, Squad Battles, Draft.
3. SBC persistence/stable IDs, then the SBC groups/challenges page.
4. Objectives and Season Pass, on the shared reward model.
5. Selected catalogue editors as needed.
6. Remaining browser and hosted acceptance checks.
7. Gameplay content (section 6): Squad Battles pool and market emulation, once their scope is agreed.

For every new module: trace current behavior, agree its exact scope, implement
backend and UI together, run focused checks, and complete browser review before
marking it done. Proposed routes/menu layouts are not implemented by this document.
