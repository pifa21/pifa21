-- Anti Revival (owner request, 2026-10-17; release 3.0.3 rebuilt): a Consumables Pack in the Store's club and consumables
-- tab (store_section 'tokens', with the Club Identity, My Stadium and Tifo packs of migration 192). It holds the most items
-- a pack may (packs.json maxPackSize, 75), every one different (PackOpeningService.CreateRandomConsumablesPackAsync draws
-- distinct cards): all 22 chemistry styles, all 20 position changes and 33 of the 42 manager league cards, from FIFA 21's
-- own consumables (the non-player drop table). 15,000 coins, or 200 FIFA Points (store_points_price, migration 192's rate:
-- 75 coins per point, rounded up to 10). Replay-safe: a pack that already exists by name is kept as it is.
SET CONSTRAINTS ALL IMMEDIATE;
SELECT set_config('ultimateteam.content_publish', 'on', true);

DO $$
DECLARE
    next_id bigint;
BEGIN
    IF EXISTS (SELECT 1 FROM ultimateteam.store_packs WHERE name = 'Consumables Pack') THEN RETURN; END IF;
    SELECT greatest(
        coalesce((SELECT max(pack_id) FROM ultimateteam.store_packs), 0),
        coalesce((SELECT max(pack_id) FROM ultimateteam.owned_legacy_pack_definitions), 0),
        coalesce((SELECT max(offer_id) FROM ultimateteam.token_store_listings), 0)) + 1 INTO next_id;
    INSERT INTO ultimateteam.store_packs(pack_id, kind, enabled, name, bio, price, points_price, store_points_price, size,
        gold_weight, silver_weight, bronze_weight, rare_slots, manager_chance, chem_style_chance, store_group,
        include_general_pool, random_consumable_count, consumable_mix, store_listed, store_section)
    VALUES (next_id, 'store', true, 'Consumables Pack',
        '75 consumables, all different: every chemistry style, every position change and 33 manager league cards.',
        15000, 0, 200, 75,
        0, 0, 0, 0, 0, 0, 'special',
        false, 75, '{"chemistry_style": 22, "position_modifier": 20, "manager_league": 33}'::jsonb, true, 'tokens');
END $$;

SELECT set_config('ultimateteam.content_publish', '', true);
INSERT INTO ultimateteam.schema_migrations(version) VALUES(193);
