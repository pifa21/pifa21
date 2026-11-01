-- Anti Revival (owner request, 2026-10-26), FIFA 21, release 3.0.26. Replay-safe; nothing a club owns is changed.
--
-- 1. Two custom cards (migration 195) had the Champions League card type itself: 98 Messi (235039047) and 93 Neymar Jr
--    (134408599). Every card of that type belongs to the ucl competition group (PromoGroupsTests), which these are not, so
--    they take the UCL Road to the Knockouts type (rarity 50), the same blue UCL design (custom-cards/cards.json style).
-- 2. Each custom card SBC (AR_CUSTOM_<resource id>) pays the card itself (reward type PLAYER) instead of a one-card pack:
--    FIFA shows the card as the SBC's reward tile, and completing it puts the card straight into Unassigned. The packs of
--    migration 195 stay (never sold; a copy a club already holds still opens).
-- 3. Managers Pack: 75 managers, all different (random_manager_count, PackOpeningService.CreateRandomManagersPackAsync),
--    15,000 coins or 200 FIFA Points (migration 192's rate), with the Tifo, My Stadium, Club Identity and Consumables packs.
-- 4. Those club packs were in the Store tab FIFA 21 names with FUT_STORE_CAT_KITS_NAME, a string the game has no text for
--    (it showed "*FUT_STORE_CAT_KITS_NAME"; the label is chosen inside CardsDLL by tab, and only a mod of the game's own
--    language files could name it). They move to the Promo Packs tab (store group special), whose name the game has.
SET CONSTRAINTS ALL IMMEDIATE;
SELECT set_config('ultimateteam.content_publish', 'on', true);

-- ---------------------------------------------------------------- 1. the UCL Road to the Knockouts type
UPDATE ultimateteam.player_card_definitions p
SET card_type_id = (SELECT q.card_type_id FROM ultimateteam.player_card_definitions q JOIN ultimateteam.card_types t USING (card_type_id)
        JOIN ultimateteam.native_rarities r ON r.native_rarity_id = t.native_rarity_id
        WHERE r.native_rareflag = 50 GROUP BY q.card_type_id ORDER BY count(*) DESC, q.card_type_id LIMIT 1)
FROM ultimateteam.item_definitions d
WHERE d.definition_id = p.definition_id AND d.family_id = 1 AND d.native_resource_id IN (235039047, 134408599);

-- ---------------------------------------------------------------- 2. the SBCs pay the card
UPDATE ultimateteam.sbc_sets
SET definition = jsonb_set(definition, '{rewards}', jsonb_build_object('entries', jsonb_build_array(jsonb_build_object(
        'type', 'PLAYER', 'attributes', jsonb_build_object('resourceId', substr(set_key, length('AR_CUSTOM_') + 1)::bigint)))))
WHERE set_key LIKE 'AR!_CUSTOM!_%' ESCAPE '!' AND substr(set_key, length('AR_CUSTOM_') + 1) ~ '^[0-9]+$'
  AND definition #>> '{rewards,entries,0,type}' = 'PACK';

-- ---------------------------------------------------------------- 3. Managers Pack, 4. the Promo Packs tab
DO $$
DECLARE
    next_id bigint;
BEGIN
    IF NOT EXISTS (SELECT 1 FROM ultimateteam.store_packs WHERE name = 'Managers Pack') THEN
        SELECT greatest(
            coalesce((SELECT max(pack_id) FROM ultimateteam.store_packs), 0),
            coalesce((SELECT max(pack_id) FROM ultimateteam.owned_legacy_pack_definitions), 0),
            coalesce((SELECT max(offer_id) FROM ultimateteam.token_store_listings), 0)) + 1 INTO next_id;
        INSERT INTO ultimateteam.store_packs(pack_id, kind, enabled, name, bio, price, points_price, store_points_price, size,
            gold_weight, silver_weight, bronze_weight, rare_slots, manager_chance, chem_style_chance, store_group,
            include_general_pool, random_manager_count, store_listed)
        VALUES (next_id, 'store', true, 'Managers Pack', '75 managers, all different.',
            15000, 0, 200, 75,
            0, 0, 0, 0, 0, 0, 'special',
            false, 75, true);
    END IF;
END $$;

UPDATE ultimateteam.store_packs SET store_section = NULL, store_group = 'special'
WHERE kind = 'store' AND store_section = 'tokens' AND coalesce(store_listed, false)
  AND name IN ('Club Identity Pack', 'My Stadium Pack', 'Tifo Pack', 'Consumables Pack');

SELECT set_config('ultimateteam.content_publish', '', true);
INSERT INTO ultimateteam.schema_migrations(version) VALUES(196);
