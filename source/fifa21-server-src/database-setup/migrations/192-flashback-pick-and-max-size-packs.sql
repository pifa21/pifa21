-- Anti Revival (owner request, 2026-10-17), FIFA 21:
--
-- 1. Flashback Pack (migration 191) becomes a Player Pick: one token offering 5 different Flashback cards (the named pool
--    flashbacks, ResourcePools.Flashbacks, which takes the place of the general pool in the draw), of which the player
--    keeps one. Price unchanged.
-- 2. Club customization tab (migration 186): every pack holds the most items a pack may (packs.json maxPackSize, 75),
--    every item different. FIFA 21's pools are larger than that (1,381 kits, 663 badges, 113 balls, 80 stadiums, 365
--    sellable tifos, 45 goal songs, 52 nicknames, 23 pitch line colours, 3 mow patterns), so the pack size is the limit:
--      Club Identity Pack  25 kits, 25 club badges, 25 match balls (it replaces the Club Kits, Club Badges and Match Balls
--                          packs; it no longer holds a stadium: stadiums are in the My Stadium Pack)
--      My Stadium Pack     25 stadium cards and 50 My Stadium items: 10 pitch line colours, 3 mow patterns, 12 club
--                          nicknames, 12 goal songs and 13 tifos (it replaces the Stadiums Pack; a pack holding both
--                          identity_pack and vanity_pack opens both, PackOpeningService)
--      Tifo Pack           75 tifos: 50 from the basic collection, 25 club or player tifos
--    Club Kits, Club Badges, Match Balls and Stadiums packs are taken off the Store (store_listed and enabled false). They
--    are not deleted: copies a club already owns still open from My Packs. Every item is still one the club does not own
--    yet while any are left (a My Stadium slot with nothing left is skipped, as before), so a club that owns nearly
--    everything gets fewer items. Prices are unchanged, except the merged My Stadium Pack, which costs what the Stadiums
--    Pack did (10,000 coins instead of 5,000).
-- 3. Promo section player packs (kevin, kxyn, Rageed and the league packs, migrations 181 and 191): 24 Rare Gold players
--    instead of 10, with the same odds and filters; prices unchanged. The Rageed Card, Prime Icon, Pro Card and Flashback
--    packs are not player packs of this kind and keep their contents.
-- 4. Prime Icon Pack (the reward of the kevin, kxyn and Rageed SBCs, migration 182) becomes a Player Pick: choose one of
--    5 Prime Icons (the named pool prime_icons, ResourcePools.PrimeIcons). Packs a club already owns open the same way.
-- 5. New store pack "81+ Promo Player Pick" (Promo section): a Player Pick of 4 players rated 81+ (as the other Player
--    Picks offer), 15,000 coins (the store 82+ Player Pick's price before migration 097 retired it). Its choices may be any
--    kind of card: the general pool plus every active promo (Team of the Week, the event promos, Team of the Year), with
--    the Promo section packs' odds (migration 183: TOTW 10%, event promos 12%, TOTY 2%).
-- 6. FUT Champions any time: rules/seasons.json weekendLeague.lengthSeconds becomes a whole week (604800; the old
--    Friday-to-Monday 259200 only, so an operator's own value stays), so a Weekend League is always live, and
--    weekendLeague.alwaysOpen (true in the bundled file; start-up adds the missing key) enters every club without
--    FUT Champions Points (WeekendLeagueService.Qualified).
-- 7. FIFA Points (owner, 2026-10-17: "set the points to 50,000 for all players"): every club with fewer than 50,000 FIFA
--    Points is raised to 50,000; a club holding more keeps its own (nothing is ever lowered). New clubs start with
--    rules/club.json startingFifaPoints (50,000; start-up adds the missing key, RelationalClubRepository reads it).
-- 8. Every coin Store pack can also be bought with FIFA Points: the new column store_points_price (the points price of
--    the coin Store tile itself; points_price stays the Token Store offer's price) = the coin price at 75 coins per point
--    (FIFA 21's Premium Gold Pack, 7,500 coins or 100 points), rounded up to a multiple of 10, at least 10. The player
--    chooses the currency in the Store (StoreService). Token Store offers are unchanged.
-- 0. Migration 191's league and Flashback packs get the store listing flag the operator panel reads (they already sold).
-- Section 7 is the only change to club data, and it only adds FIFA Points. Packs are changed by name and every step is
-- replay-safe.
SET CONSTRAINTS ALL IMMEDIATE;
-- Section 8's column, added before any pack row changes.
ALTER TABLE ultimateteam.store_packs ADD COLUMN IF NOT EXISTS store_points_price bigint
    CONSTRAINT store_packs_store_points_price_nonnegative CHECK (store_points_price IS NULL OR store_points_price >= 0);
-- The store reads both tables through one UNION ALL, so the owned definitions carry the same column (always null).
ALTER TABLE ultimateteam.owned_legacy_pack_definitions ADD COLUMN IF NOT EXISTS store_points_price bigint;
SELECT set_config('ultimateteam.content_publish', 'on', true);

-- ---------------------------------------------------------------- 0. migration 191's packs in the panel's listing
-- They were created switched on without the store listing flag (as migration 188 found for 181's packs): they sell in the
-- Promo tab already; this makes the operator panel's listing agree.
UPDATE ultimateteam.store_packs SET store_listed = true
WHERE kind = 'store' AND store_listed IS NULL AND enabled
  AND name IN ('Premier League Pack', 'LaLiga Pack', 'Serie A Pack', 'Bundesliga Pack', 'Ligue 1 Pack', 'Rest of World Pack', 'Flashback Pack');

-- ---------------------------------------------------------------- 1. Flashback Pack: 1 of 5 Flashbacks
UPDATE ultimateteam.store_packs
SET player_pick_count = 5, size = 1, rare_slots = 0, min_rating = 0, promo_only = false,
    include_general_pool = true, resource_pool = 'flashbacks', category_chances = '{}'::jsonb,
    bio = 'A Player Pick: choose one of 5 Flashback players.'
WHERE kind = 'store' AND name = 'Flashback Pack';

-- ---------------------------------------------------------------- 2. club customization packs
UPDATE ultimateteam.store_packs
SET size = 75, identity_pack = '{"kits": 25, "badges": 25, "balls": 25}'::jsonb,
    bio = '25 kits, 25 club badges and 25 match balls for your club, ones you do not own yet while there are any left.'
WHERE kind = 'store' AND name = 'Club Identity Pack' AND store_section = 'tokens';

UPDATE ultimateteam.store_packs
SET size = 75, identity_pack = '{"stadiums": 25}'::jsonb, price = greatest(price, 10000),
    vanity_pack = jsonb_build_object('slots', (SELECT jsonb_agg(slot ORDER BY ord) FROM (
        SELECT 1 AS ord, '{"subtypes": [506]}'::jsonb AS slot FROM generate_series(1, 10)
        UNION ALL SELECT 2, '{"subtypes": [505]}'::jsonb FROM generate_series(1, 3)
        UNION ALL SELECT 3, '{"subtypes": [518]}'::jsonb FROM generate_series(1, 12)
        UNION ALL SELECT 4, '{"subtypes": [517]}'::jsonb FROM generate_series(1, 12)
        UNION ALL SELECT 5, '{"subtypes": [500], "pools": [{"weight": 1, "min": 6800000, "max": 6809999}]}'::jsonb FROM generate_series(1, 8)
        UNION ALL SELECT 6, '{"subtypes": [500], "pools": [{"weight": 70, "min": 6800000, "max": 6809999}, {"weight": 30, "max": 6799999}]}'::jsonb
            FROM generate_series(1, 5)) slots)),
    bio = '25 stadiums and 50 My Stadium items: pitch line colours, mow patterns, club nicknames, goal songs and tifos.'
WHERE kind = 'store' AND name = 'My Stadium Pack' AND vanity_pack IS NOT NULL;

UPDATE ultimateteam.store_packs
SET size = 75,
    vanity_pack = jsonb_build_object('slots', (SELECT jsonb_agg(slot ORDER BY ord) FROM (
        SELECT 1 AS ord, '{"subtypes": [500], "pools": [{"weight": 1, "min": 6800000, "max": 6809999}]}'::jsonb AS slot FROM generate_series(1, 50)
        UNION ALL SELECT 2, '{"subtypes": [500], "pools": [{"weight": 1, "max": 6799999}]}'::jsonb FROM generate_series(1, 25)) slots)),
    bio = '75 tifos for My Stadium: 50 from the basic collection and 25 club or player tifos.'
WHERE kind = 'store' AND name = 'Tifo Pack' AND vanity_pack IS NOT NULL;

UPDATE ultimateteam.store_packs SET store_listed = false, enabled = false
WHERE kind = 'store' AND store_section = 'tokens' AND name IN ('Club Kits Pack', 'Club Badges Pack', 'Match Balls Pack', 'Stadiums Pack');

-- ---------------------------------------------------------------- 3. Promo section player packs: 24 players
UPDATE ultimateteam.store_packs SET size = 24, rare_slots = 24,
    bio = replace(bio, 'Ten Rare Gold players', '24 Rare Gold players')
WHERE kind = 'store' AND store_group = 'special' AND size = 10 AND rare_slots = 10 AND resource_pool IS NULL
  AND name IN ('kevin Pack', 'kxyn Pack', 'Rageed Pack', 'Premier League Pack', 'LaLiga Pack', 'Serie A Pack',
               'Bundesliga Pack', 'Ligue 1 Pack', 'Rest of World Pack');

-- ---------------------------------------------------------------- 4. Prime Icon Pack: 1 of 5 Prime Icons
UPDATE ultimateteam.store_packs
SET player_pick_count = 5, size = 1, rare_slots = 0, min_rating = 0, promo_only = false,
    include_general_pool = true, allowed_rareflags = ARRAY[12]::bigint[], category_chances = '{}'::jsonb,
    bio = 'A Player Pick: choose one of 5 Prime Icons.'
WHERE kind = 'store' AND name = 'Prime Icon Pack' AND resource_pool = 'prime_icons';

-- ---------------------------------------------------------------- 5. 81+ Promo Player Pick
DO $$
DECLARE
    next_id bigint;
    promo_odds jsonb;
BEGIN
    IF EXISTS (SELECT 1 FROM ultimateteam.store_packs WHERE name = '81+ Promo Player Pick') THEN RETURN; END IF;
    SELECT greatest(
        coalesce((SELECT max(pack_id) FROM ultimateteam.store_packs), 0),
        coalesce((SELECT max(pack_id) FROM ultimateteam.owned_legacy_pack_definitions), 0),
        coalesce((SELECT max(offer_id) FROM ultimateteam.token_store_listings), 0)) + 1 INTO next_id;
    SELECT category_chances INTO promo_odds FROM ultimateteam.store_packs WHERE kind = 'store' AND name = 'kevin Pack' ORDER BY pack_id LIMIT 1;
    INSERT INTO ultimateteam.store_packs(pack_id, kind, enabled, name, bio, price, points_price, size,
        gold_weight, silver_weight, bronze_weight, rare_slots, min_rating, store_group, player_pick_count,
        include_general_pool, category_chances, promo_codes, store_listed)
    VALUES (next_id, 'store', true, '81+ Promo Player Pick',
        'Choose one of 4 players rated 81 or higher. Any card can appear: Team of the Week, event promos and Team of the Year.',
        15000, 0, 1,
        -- min_rating is the draw's floor; player_pick_min_rating stays null: it names the reward picks a "N+ Player Pick"
        -- reward resolves to (PackRules.PlayerPickPacks), and this store pick is not one.
        100, 0, 0, 1, 81, 'special', 4,
        true, coalesce(promo_odds, '{"totw": 0.10, "other_promo": 0.12, "toty": 0.02, "icon": 0}'::jsonb),
        ARRAY(SELECT code FROM ultimateteam.promos
            WHERE status = 'active' AND odds_category IN ('totw', 'other_promo', 'toty')
              AND code NOT IN ('silver_totw', 'fut_champions', 'developer_cards') ORDER BY promo_id),
        true);
END $$;

-- ---------------------------------------------------------------- 6. FUT Champions any time
UPDATE ultimateteam.content_rules SET value = '604800'::jsonb, updated_at = now()
WHERE file = 'seasons' AND path = '["weekendLeague","lengthSeconds"]'::jsonb AND value = '259200'::jsonb;

-- ---------------------------------------------------------------- 7. 50,000 FIFA Points for every club (never lowered)
UPDATE ultimateteam.clubs SET fifa_points = 50000 WHERE fifa_points < 50000;

-- ---------------------------------------------------------------- 8. every coin pack also for FIFA Points
UPDATE ultimateteam.store_packs SET store_points_price = greatest(10, (ceil(price / 750.0) * 10)::bigint)
WHERE kind = 'store' AND price > 0;

SELECT set_config('ultimateteam.content_publish', '', true);
INSERT INTO ultimateteam.schema_migrations(version) VALUES(192);
