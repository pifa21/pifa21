-- Anti Revival (owner request, 2026-10-15):
--
-- 1. The custom 99 RAGEED Icon, resource 251679041 (15 x 2^24 + 20801). It is a card of its own, built like the
--    developers' Pro cards (migration 066): a new item definition and player card definition copied from Cristiano
--    Ronaldo's base card 20801 (Portugal) and changed, so his own cards (20801 and every revision of it) are untouched.
--    It is an Icon the way FIFA 21's own Icons are: the Icon card type (R9 Ronaldo 37576's), the Icons club (native
--    112658) and league (native 2118); FIFA draws the Icon card art from that. 99 ST, Portugal, right foot, 5-star weak
--    foot and skill moves, an ST's face stats 97/99/92/96/54/91, untradeable, the Pro cards' positive traits. Its name
--    is RAGEED (display name, custom label and the name overrides). Its portrait is the owner's photo,
--    runtime-source/ultimateteam21/custom-playerheads/p251679041.dds (served to FIFA as the card's own dynamic head).
--    rules/cards.json lists it grant-only, so no pack, pick, SBC, Draft or onboarding draw offers it; custom-players.json
--    holds the same card for the JSON catalogue (SHA-256 below).
-- 2. eligible_accounts on store packs: null keeps a pack for every club (every existing pack); a list keeps the pack for
--    clubs whose account name is listed. StoreService neither lists nor sells it to anyone else.
-- 3. The "Rageed Card" pack: one card from the named pool rageed_card (the RAGEED Icon), 1 coin (the Store sells and
--    lists only packs with a currency: a 0-coin pack has none), in the Store's Promo
--    section, for the account regeed only, once per club (purchase_limit 1). The purchase locks the club row and checks
--    club_pack_purchases in the same transaction that creates the card and counts the purchase, so a repeated or
--    concurrent request cannot open it twice; the count survives restarts.
-- 4. Promo section (store group special) is Gold only: the kxyn, Rageed and kevin packs (migration 181, all Gold) now draw
--    special players and events in their rare slots: Team of the Week 10%, the event promos (Ones to Watch, Rulebreakers,
--    Road to the Final, FUT Freeze, Headliners, Future Stars, What If, FUT Birthday, TOTS...) 12%, Team of the Year 2%,
--    from FIFA 21's own promo groups (the packs name them as promo sources, so they draw whatever the content schedule
--    has open) and still limited to their clubs or nations; a slot whose category has no eligible
--    card falls back to a Gold Rare, so the pack always opens (migration 181's reason for not forcing a special). The
--    My Stadium Pack, the one non-Gold pack in that section, is taken off the store listing (kept, not deleted; copies a
--    club owns still open from My Packs).
SET CONSTRAINTS ALL DEFERRED;
SELECT set_config('ultimateteam.content_publish', 'on', true);

-- ---------------------------------------------------------------- 1. the RAGEED Icon
CREATE TEMP TABLE rageed_card ON COMMIT DROP AS
SELECT b.definition_id AS base_definition,
       (SELECT max(definition_id) FROM ultimateteam.item_definitions) + 1 AS card_definition,
       (SELECT n.card_type_id FROM ultimateteam.player_card_definitions n JOIN ultimateteam.item_definitions nd
            ON nd.definition_id = n.definition_id WHERE nd.family_id = 1 AND nd.native_resource_id = 37576) AS icon_type,
       (SELECT team_id FROM ultimateteam.teams WHERE native_team_id = 112658) AS icons_team,
       (SELECT league_id FROM ultimateteam.leagues WHERE native_league_id = 2118) AS icons_league,
       (SELECT nation_id FROM ultimateteam.nations WHERE native_nation_id = 38) AS portugal
FROM ultimateteam.item_definitions b
WHERE b.family_id = 1 AND b.game_year = 2021 AND b.native_resource_id = 20801
  AND NOT EXISTS (SELECT 1 FROM ultimateteam.item_definitions d WHERE d.family_id = 1 AND d.native_resource_id = 251679041);

INSERT INTO ultimateteam.item_definitions
SELECT (jsonb_populate_record(NULL::ultimateteam.item_definitions, to_jsonb(d) || jsonb_build_object(
    'definition_id', s.card_definition, 'native_resource_id', 251679041, 'native_asset_id', 20801, 'display_name', 'RAGEED',
    'catalog_order', (SELECT max(o.catalog_order) FROM ultimateteam.item_definitions o WHERE o.family_id = 1
        AND o.native_resource_id IN (167996618, 167988548, 167983460, 168019987, 167984358, 167961228))))).*
FROM rageed_card s JOIN ultimateteam.item_definitions d ON d.definition_id = s.base_definition;

INSERT INTO ultimateteam.player_card_definitions
SELECT (jsonb_populate_record(NULL::ultimateteam.player_card_definitions, to_jsonb(p) || jsonb_build_object(
    'definition_id', s.card_definition, 'card_type_id', s.icon_type,
    'team_id', s.icons_team, 'league_id', s.icons_league, 'nation_id', s.portugal,
    'rating', 99, 'position', 'ST', 'preferred_foot', 'Right', 'weak_foot', 5, 'skill_moves', 5,
    'work_rate_attack', 'High', 'work_rate_defense', 'Medium', 'default_untradeable', true,
    'first_name_override', 'RAGEED', 'last_name_override', 'RAGEED', 'common_name_override', 'RAGEED',
    'custom_card_label', '99 RAGEED Icon', 'replacement_resource_ids', NULL,
    'dynamic_image_resource_id', NULL, 'head_resource_id', NULL, 'custom_head_id', NULL)
    -- Two objects: one jsonb_build_object call takes at most 100 arguments.
    || jsonb_build_object(
    'face_slot_0', 97, 'face_slot_1', 99, 'face_slot_2', 92, 'face_slot_3', 96, 'face_slot_4', 54, 'face_slot_5', 91,
    'acceleration', 97, 'sprint_speed', 97, 'positioning', 99, 'finishing', 99, 'shot_power', 99, 'long_shots', 98,
    'volleys', 98, 'penalties', 97, 'vision', 92, 'crossing', 88, 'free_kick_accuracy', 92, 'short_passing', 93,
    'long_passing', 88, 'curve', 94, 'agility', 96, 'balance', 92, 'reactions', 98, 'ball_control', 97, 'dribbling', 96,
    'composure', 98, 'interceptions', 50, 'heading_accuracy', 96, 'marking', 45, 'standing_tackle', 52,
    'sliding_tackle', 48, 'jumping', 95, 'stamina', 90, 'strength', 91, 'aggression', 75))).*
FROM rageed_card s JOIN ultimateteam.player_card_definitions p ON p.definition_id = s.base_definition;

-- Traits: the positive mask every Pro card carries (17007562) and trait2 bit 1, as in custom-players.json.
INSERT INTO ultimateteam.player_card_traits(definition_id, trait_id, source_native_player_id, source_sha256)
SELECT s.card_definition, t.trait_id, 20801, 'f9b8864d82eebadf639668264a641418a731e3b0391aa464a6e7f58e1191091b'
FROM rageed_card s
JOIN ultimateteam.traits t ON ((CASE t.mask_word WHEN 1 THEN 17007562::bigint ELSE 1::bigint END) & t.bit_value) <> 0
ORDER BY t.trait_id;
SET CONSTRAINTS ALL IMMEDIATE;

-- ---------------------------------------------------------------- 2. packs reserved for named accounts
ALTER TABLE ultimateteam.store_packs ADD COLUMN IF NOT EXISTS eligible_accounts text[];
-- The store reads both tables through one UNION ALL, so the owned definitions carry the same column (always null).
ALTER TABLE ultimateteam.owned_legacy_pack_definitions ADD COLUMN IF NOT EXISTS eligible_accounts text[];

-- ---------------------------------------------------------------- 3. the Rageed Card pack
DO $$
DECLARE
    next_id bigint;
BEGIN
    IF NOT EXISTS (SELECT 1 FROM ultimateteam.store_packs WHERE name = 'Rageed Card') THEN
        SELECT greatest(
            coalesce((SELECT max(pack_id) FROM ultimateteam.store_packs), 0),
            coalesce((SELECT max(pack_id) FROM ultimateteam.owned_legacy_pack_definitions), 0),
            coalesce((SELECT max(offer_id) FROM ultimateteam.token_store_listings), 0)) + 1 INTO next_id;
        INSERT INTO ultimateteam.store_packs(pack_id, kind, enabled, name, bio, price, points_price, size,
            gold_weight, silver_weight, bronze_weight, rare_slots, min_rating, store_group, admin_only,
            include_general_pool, resource_pool, category_chances, purchase_limit, store_listed, store_untradeable,
            eligible_accounts)
        VALUES (next_id, 'store', true, 'Rageed Card', 'The 99 RAGEED Icon. One per club, for Rageed only.', 1, 0, 1,
            100, 0, 0, 1, 0, 'special', false,
            false, 'rageed_card', '{}'::jsonb, 1, true, true,
            ARRAY['regeed']);
    END IF;
END $$;

-- ---------------------------------------------------------------- 4. the Promo section: Gold packs only
UPDATE ultimateteam.store_packs
SET category_chances = '{"totw": 0.10, "other_promo": 0.12, "toty": 0.02, "icon": 0}'::jsonb,
    -- The promos these packs draw from, whatever the content schedule has open today (a pack's own promo sources are
    -- added to the active ones; GameContext.CaptureCardDraw): every active TOTW, event and TOTY promo in the catalogue.
    promo_codes = ARRAY(SELECT code FROM ultimateteam.promos
        WHERE status = 'active' AND odds_category IN ('totw', 'other_promo', 'toty')
          AND code NOT IN ('silver_totw', 'fut_champions', 'developer_cards') ORDER BY promo_id),
    bio = CASE name
        WHEN 'kxyn Pack' THEN 'Ten Rare Gold players from Chile, Brazil and the rest of South America, with Team of the Week, event promo and Team of the Year chances.'
        WHEN 'Rageed Pack' THEN 'Ten Rare Gold players from Manchester United, Sporting CP, Juventus (Piemonte Calcio) and Real Madrid, with Team of the Week, event promo and Team of the Year chances.'
        ELSE 'Ten Rare Gold players from Chelsea, Barcelona and Liverpool, with Team of the Week, event promo and Team of the Year chances.' END
WHERE kind = 'store' AND name IN ('kxyn Pack', 'Rageed Pack', 'kevin Pack') AND store_group = 'special'
  AND gold_weight = 100 AND silver_weight = 0 AND bronze_weight = 0;

UPDATE ultimateteam.store_packs SET store_listed = false, enabled = false
WHERE kind = 'store' AND store_group = 'special' AND vanity_pack IS NOT NULL AND name = 'My Stadium Pack';

SELECT set_config('ultimateteam.content_publish', '', true);
INSERT INTO ultimateteam.schema_migrations(version) VALUES(183);
