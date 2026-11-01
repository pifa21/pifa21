-- Anti Revival account SBCs (FIFA 21): kevin, kxyn and Rageed, each one 11-player challenge whose set reward is one Prime
-- Icon Pack. Requirements use the existing rule vocabulary (rules/sbc.json) and are validated on submit against the cards'
-- own catalogue values (SbcService.Validation): NATION_PLAYERS / CLUB_PLAYERS count cards whose "nation" / "teamid" is the
-- selected id; SAME_CLUB caps any one club; RATING is the retail squad rating; CHEMISTRY is FIFA 21's chemistry computed by
-- the server. Ids are FIFA 21's, read from its players.json: Egypt 111, Chile 55, Spain 45, Brazil 54, Palestine 180 (one
-- card in FIFA 21: Khalili, 66, Hammarby IF), Chelsea 5, FC Barcelona 241, Liverpool 9, Manchester United 11, Real Madrid
-- 243, Sporting CP 237, Juventus = Piemonte Calcio 114153 (FIFA 21 holds no Juventus licence).
-- FIFA 21 shows and checks only the first six requirement lines (SbcText.Ceiling); each of these challenges has seven, so
-- chemistry, which the squad screen always shows as a number, is the seventh: the server still checks it and the challenge
-- description lists it.
--
-- Prime Icon Pack: one card drawn uniformly from the catalogue's prime_icons promo group (migration 076) through the
-- named pool of the same name (ResourcePools.PrimeIcons, a fixed draw: never a Base or Mid Icon, never a substitute).
-- Grant only (admin_only): it is never sold, only awarded. The sets name its id, chosen as migration 154 does.
SET CONSTRAINTS ALL IMMEDIATE;
SELECT set_config('ultimateteam.content_publish', 'on', true);

DO $$
DECLARE
    prime_pack bigint;
    reward jsonb;
BEGIN
    SELECT pack_id INTO prime_pack FROM ultimateteam.store_packs WHERE name = 'Prime Icon Pack' AND resource_pool = 'prime_icons'
    ORDER BY pack_id LIMIT 1;
    IF prime_pack IS NULL THEN
        SELECT greatest(
            coalesce((SELECT max(pack_id) FROM ultimateteam.store_packs), 0),
            coalesce((SELECT max(pack_id) FROM ultimateteam.owned_legacy_pack_definitions), 0),
            coalesce((SELECT max(offer_id) FROM ultimateteam.token_store_listings), 0)) + 1 INTO prime_pack;
        INSERT INTO ultimateteam.store_packs(pack_id, kind, enabled, name, bio, price, points_price, size,
            gold_weight, silver_weight, bronze_weight, rare_slots, min_rating, store_group, admin_only,
            include_general_pool, resource_pool, category_chances)
        VALUES (prime_pack, 'store', false, 'Prime Icon Pack', 'One random Prime Icon.', 0, 0, 1,
            100, 0, 0, 1, 0, 'special', true,
            false, 'prime_icons', '{}'::jsonb);
    END IF;
    reward := jsonb_build_object('entries', jsonb_build_array(jsonb_build_object('type', 'PACK',
        'attributes', jsonb_build_object('packId', prime_pack, 'name', 'Prime Icon Pack', 'count', 1))));

    INSERT INTO ultimateteam.sbc_sets(set_key, definition) VALUES
    ('AR_KEVIN', jsonb_build_object(
        'id', 'AR_KEVIN', 'tabId', 8, 'name', 'kevin', 'repeatable', false, 'state', 'available',
        'description', 'Chelsea, Liverpool and Barcelona with an Egyptian star. Reward: one Prime Icon Pack.',
        'rewards', reward,
        'challenges', jsonb_build_array(jsonb_build_object(
            'id', 'AR_KEVIN_SQUAD', 'number', 1, 'order', 1, 'name', 'kevin', 'difficulty', 4, 'formation', 'f442',
            'description', 'At least 1 Egyptian, 3 Chelsea, 1 Barcelona and 2 Liverpool players; no more than 3 from one club; squad rating 85; chemistry 95.',
            'rewards', jsonb_build_object('entries', jsonb_build_array()),
            'requirements', jsonb_build_object('rules', jsonb_build_array(
                jsonb_build_object('type', 'PLAYERS', 'attributes', jsonb_build_object('min', 11, 'max', 11)),
                jsonb_build_object('type', 'NATION_PLAYERS', 'attributes', jsonb_build_object('nationId', 111, 'selectionName', 'Egypt', 'min', 1)),
                jsonb_build_object('type', 'CLUB_PLAYERS', 'attributes', jsonb_build_object('clubId', 5, 'selectionName', 'Chelsea', 'min', 3)),
                jsonb_build_object('type', 'CLUB_PLAYERS', 'attributes', jsonb_build_object('clubId', 241, 'selectionName', 'FC Barcelona', 'min', 1)),
                jsonb_build_object('type', 'CLUB_PLAYERS', 'attributes', jsonb_build_object('clubId', 9, 'selectionName', 'Liverpool', 'min', 2)),
                jsonb_build_object('type', 'SAME_CLUB', 'attributes', jsonb_build_object('max', 3)),
                jsonb_build_object('type', 'RATING', 'attributes', jsonb_build_object('min', 85)),
                jsonb_build_object('type', 'CHEMISTRY', 'attributes', jsonb_build_object('min', 95)))))))),
    ('AR_KXYN', jsonb_build_object(
        'id', 'AR_KXYN', 'tabId', 8, 'name', 'kxyn', 'repeatable', false, 'state', 'available',
        'description', 'A Chilean, a Spaniard, a Brazilian and a Barcelona player, every one from a different club. Reward: one Prime Icon Pack.',
        'rewards', reward,
        'challenges', jsonb_build_array(jsonb_build_object(
            'id', 'AR_KXYN_SQUAD', 'number', 1, 'order', 1, 'name', 'kxyn', 'difficulty', 5, 'formation', 'f442',
            'description', 'At least 1 Chilean, 1 Barcelona, 1 Spanish and 1 Brazilian player; no two players from the same club; squad rating 88; chemistry 99.',
            'rewards', jsonb_build_object('entries', jsonb_build_array()),
            'requirements', jsonb_build_object('rules', jsonb_build_array(
                jsonb_build_object('type', 'PLAYERS', 'attributes', jsonb_build_object('min', 11, 'max', 11)),
                jsonb_build_object('type', 'NATION_PLAYERS', 'attributes', jsonb_build_object('nationId', 55, 'selectionName', 'Chile', 'min', 1)),
                jsonb_build_object('type', 'CLUB_PLAYERS', 'attributes', jsonb_build_object('clubId', 241, 'selectionName', 'FC Barcelona', 'min', 1)),
                jsonb_build_object('type', 'NATION_PLAYERS', 'attributes', jsonb_build_object('nationId', 45, 'selectionName', 'Spain', 'min', 1)),
                jsonb_build_object('type', 'NATION_PLAYERS', 'attributes', jsonb_build_object('nationId', 54, 'selectionName', 'Brazil', 'min', 1)),
                jsonb_build_object('type', 'SAME_CLUB', 'attributes', jsonb_build_object('max', 1)),
                jsonb_build_object('type', 'RATING', 'attributes', jsonb_build_object('min', 88)),
                jsonb_build_object('type', 'CHEMISTRY', 'attributes', jsonb_build_object('min', 99)))))))),
    ('AR_RAGEED', jsonb_build_object(
        'id', 'AR_RAGEED', 'tabId', 8, 'name', 'Rageed', 'repeatable', false, 'state', 'available',
        'description', 'Manchester United, Juventus (Piemonte Calcio), Real Madrid and Sporting CP with a Palestinian player. Reward: one Prime Icon Pack.',
        'rewards', reward,
        'challenges', jsonb_build_array(jsonb_build_object(
            'id', 'AR_RAGEED_SQUAD', 'number', 1, 'order', 1, 'name', 'Rageed', 'difficulty', 5, 'formation', 'f442',
            'description', 'At least 1 Palestinian, 2 Manchester United, 1 Juventus (Piemonte Calcio), 2 Real Madrid and 1 Sporting CP players; squad rating 89; chemistry 85.',
            'rewards', jsonb_build_object('entries', jsonb_build_array()),
            'requirements', jsonb_build_object('rules', jsonb_build_array(
                jsonb_build_object('type', 'PLAYERS', 'attributes', jsonb_build_object('min', 11, 'max', 11)),
                jsonb_build_object('type', 'NATION_PLAYERS', 'attributes', jsonb_build_object('nationId', 180, 'selectionName', 'Palestine', 'min', 1)),
                jsonb_build_object('type', 'CLUB_PLAYERS', 'attributes', jsonb_build_object('clubId', 11, 'selectionName', 'Manchester United', 'min', 2)),
                jsonb_build_object('type', 'CLUB_PLAYERS', 'attributes', jsonb_build_object('clubId', 114153, 'selectionName', 'Piemonte Calcio (Juventus)', 'min', 1)),
                jsonb_build_object('type', 'CLUB_PLAYERS', 'attributes', jsonb_build_object('clubId', 243, 'selectionName', 'Real Madrid', 'min', 2)),
                jsonb_build_object('type', 'CLUB_PLAYERS', 'attributes', jsonb_build_object('clubId', 237, 'selectionName', 'Sporting CP', 'min', 1)),
                jsonb_build_object('type', 'RATING', 'attributes', jsonb_build_object('min', 89)),
                jsonb_build_object('type', 'CHEMISTRY', 'attributes', jsonb_build_object('min', 85))))))))
    ON CONFLICT (set_key) DO NOTHING;

    -- Live and switched on, after every set already on the list.
    INSERT INTO ultimateteam.sbc_live(set_key, enabled)
    VALUES ('AR_KEVIN', true), ('AR_KXYN', true), ('AR_RAGEED', true)
    ON CONFLICT (set_key) DO NOTHING;
END $$;

INSERT INTO ultimateteam.schema_migrations(version) VALUES(182);
