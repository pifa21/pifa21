-- The Store's Kits tab (FIFA's category 5, where the Token Store's offers are shown) becomes the club customization tab
-- (owner, 2026-10-15): the Token Store's player-pack offers leave it and coin packs of club customization items take
-- their place, placed there by store_section 'tokens' (StoreService.StorePackTile).
--
-- 1. Every Token Store offer is unlisted, not deleted: token_store_listings keeps removed offers as reservations
--    (migration 148), so a client holding an old offer id can never buy under it, and the packs themselves stay on sale
--    for coins in their own tabs. Nothing a club owns changes.
-- 2. New coin packs, drawn by the existing pack openers from FIFA 21's own items, preferring items the club does not own
--    yet while enough remain (identity packs, migration 053; My Stadium packs, migration 123):
--      Club Kits Pack       3 kits                                    7,500 coins
--      Club Badges Pack     3 club badges                             5,000 coins
--      Match Balls Pack     3 match balls                             5,000 coins
--      Stadiums Pack        2 stadiums                               10,000 coins
--      Club Identity Pack   2 kits, 2 badges, 1 ball and 1 stadium   15,000 coins
--      Tifo Pack            3 tifos (My Stadium)                      7,500 coins
--    and the existing My Stadium Pack (83, taken off the Promo tab by migration 183) is listed again, in this tab.
-- New ids follow every pack, owned definition and Token Store offer (as migration 154 chooses them); a pack that already
-- exists by name is kept as it is, so the migration is replay-safe.
SET CONSTRAINTS ALL IMMEDIATE;
SELECT set_config('ultimateteam.content_publish', 'on', true);

UPDATE ultimateteam.token_store_listings SET listed = false WHERE listed;

DO $$
DECLARE
    pack record;
    next_id bigint;
BEGIN
    FOR pack IN
        SELECT * FROM (VALUES
            ('Club Kits Pack', '3 kits for your club, ones you do not own yet while there are any left.', 7500, 3,
                '{"kits": 3}'::jsonb, NULL::jsonb),
            ('Club Badges Pack', '3 club badges, ones you do not own yet while there are any left.', 5000, 3,
                '{"badges": 3}'::jsonb, NULL::jsonb),
            ('Match Balls Pack', '3 match balls, ones you do not own yet while there are any left.', 5000, 3,
                '{"balls": 3}'::jsonb, NULL::jsonb),
            ('Stadiums Pack', '2 stadiums for My Stadium Match Day, ones you do not own yet while there are any left.', 10000, 2,
                '{"stadiums": 2}'::jsonb, NULL::jsonb),
            ('Club Identity Pack', '2 kits, 2 club badges, 1 match ball and 1 stadium to restyle your club.', 15000, 6,
                '{"kits": 2, "badges": 2, "balls": 1, "stadiums": 1}'::jsonb, NULL::jsonb),
            ('Tifo Pack', '3 tifos for My Stadium: two from the basic collection and one club or player tifo.', 7500, 3,
                NULL::jsonb,
                '{"slots": [
                    {"subtypes": [500], "pools": [{"weight": 1, "min": 6800000, "max": 6809999}]},
                    {"subtypes": [500], "pools": [{"weight": 1, "min": 6800000, "max": 6809999}]},
                    {"subtypes": [500], "pools": [{"weight": 1, "max": 6799999}]}
                ]}'::jsonb)
        ) AS v(name, bio, price, size, identity, vanity)
    LOOP
        CONTINUE WHEN EXISTS (SELECT 1 FROM ultimateteam.store_packs WHERE name = pack.name);
        SELECT greatest(
            coalesce((SELECT max(pack_id) FROM ultimateteam.store_packs), 0),
            coalesce((SELECT max(pack_id) FROM ultimateteam.owned_legacy_pack_definitions), 0),
            coalesce((SELECT max(offer_id) FROM ultimateteam.token_store_listings), 0)) + 1 INTO next_id;
        INSERT INTO ultimateteam.store_packs(pack_id, kind, enabled, name, bio, price, points_price, size,
            gold_weight, silver_weight, bronze_weight, rare_slots, manager_chance, chem_style_chance, store_group,
            include_general_pool, identity_pack, vanity_pack, store_listed, store_section)
        VALUES (next_id, 'store', true, pack.name, pack.bio, pack.price, 0, pack.size,
            0, 0, 0, 0, 0, 0, 'special',
            false, pack.identity, pack.vanity, true, 'tokens');
    END LOOP;
END $$;

-- The existing My Stadium Pack, back on sale in this tab.
UPDATE ultimateteam.store_packs SET store_listed = true, enabled = true, store_section = 'tokens'
WHERE kind = 'store' AND name = 'My Stadium Pack' AND vanity_pack IS NOT NULL;

SELECT set_config('ultimateteam.content_publish', '', true);
INSERT INTO ultimateteam.schema_migrations(version) VALUES(186);
