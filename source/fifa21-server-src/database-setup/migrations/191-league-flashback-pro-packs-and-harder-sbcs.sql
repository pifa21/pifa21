-- Anti Revival (owner request, 2026-10-16), FIFA 21:
--
-- 1. League packs in the Store's Promo section (store group special): Premier League (FIFA 21 league 13), LaLiga Santander
--    (53), Serie A TIM (31), Bundesliga (19), Ligue 1 Uber Eats (16) and Rest of World (every other club league, not the
--    Icons, 2118). Each is built like the kevin / kxyn / Rageed packs (migrations 181 and 183): ten Rare Gold players (75+)
--    with the same Team of the Week 10%, event promo 12% and Team of the Year 2% chances and the same promo sources, limited
--    by the existing club filter (allowed_team_ids, migration 042) to the clubs of that league. The clubs are read from the
--    catalogue's own cards (the FIFA 21 "teamid" each card carries), so the list matches what the filter compares.
-- 2. Flashback Pack (Promo section): one card drawn from the catalogue's flashbacks promo group (migration 076) through the
--    named pool flashbacks (ResourcePools.Flashbacks, a fixed draw: always a Flashback card, never a substitute).
-- 3. Pro Card Pack: one of the developers' 99 Pro cards (rules/cards.json aquaProCards) through the named pool pro_cards.
--    Grant only (admin_only, never listed or sold): it is the reward of the new Pro Player SBC below, and nothing else.
-- 4. The account SBCs of migration 182 (kevin, kxyn, Rageed): fewer requirement lines, so FIFA 21 shows every one of them
--    (it shows and checks only the first six; chemistry was the seventh and did not appear in game), and harder to complete
--    (higher counts, squad ratings and chemistry). Their reward stays one Prime Icon Pack. A club that has already
--    completed one keeps it completed: progress is per club and is not touched here.
-- 5. New SBC Pro Player (AR_PRO_CARD), once per club: squad rating 90, chemistry 100, at most 2 players from one club.
--    Reward: one Pro Card Pack.
--
-- Packs that already exist by name (an earlier run, or an operator who made one) are kept as they are; new ones take the id
-- after every pack, owned definition and Token Store offer, as migration 154 does.
SET CONSTRAINTS ALL IMMEDIATE;
SELECT set_config('ultimateteam.content_publish', 'on', true);

DO $$
DECLARE
    pack record;
    next_id bigint;
    template record;
    top_five constant bigint[] := ARRAY[13, 53, 31, 19, 16];
    pro_pack bigint;
BEGIN
    -- The odds and promo sources of the account packs (migration 183), so every Gold pack in the section draws alike.
    SELECT category_chances, promo_codes INTO template FROM ultimateteam.store_packs
    WHERE kind = 'store' AND name = 'kevin Pack' ORDER BY pack_id LIMIT 1;

    -- ------------------------------------------------------------ 1. league packs
    FOR pack IN
        SELECT * FROM (VALUES
            ('Premier League Pack', 'Ten Rare Gold players from the Premier League, with Team of the Week, event promo and Team of the Year chances.', ARRAY[13]::bigint[], false),
            ('LaLiga Pack', 'Ten Rare Gold players from LaLiga Santander, with Team of the Week, event promo and Team of the Year chances.', ARRAY[53]::bigint[], false),
            ('Serie A Pack', 'Ten Rare Gold players from Serie A TIM, with Team of the Week, event promo and Team of the Year chances.', ARRAY[31]::bigint[], false),
            ('Bundesliga Pack', 'Ten Rare Gold players from the Bundesliga, with Team of the Week, event promo and Team of the Year chances.', ARRAY[19]::bigint[], false),
            ('Ligue 1 Pack', 'Ten Rare Gold players from Ligue 1 Uber Eats, with Team of the Week, event promo and Team of the Year chances.', ARRAY[16]::bigint[], false),
            ('Rest of World Pack', 'Ten Rare Gold players from every league outside the top five (Eredivisie, Liga NOS, MLS, Süper Lig and more), with Team of the Week, event promo and Team of the Year chances.', top_five, true)
        ) AS v(name, bio, leagues, exclude)
    LOOP
        CONTINUE WHEN EXISTS (SELECT 1 FROM ultimateteam.store_packs WHERE name = pack.name);
        SELECT greatest(
            coalesce((SELECT max(pack_id) FROM ultimateteam.store_packs), 0),
            coalesce((SELECT max(pack_id) FROM ultimateteam.owned_legacy_pack_definitions), 0),
            coalesce((SELECT max(offer_id) FROM ultimateteam.token_store_listings), 0)) + 1 INTO next_id;
        INSERT INTO ultimateteam.store_packs(pack_id, kind, enabled, name, bio, price, points_price, size,
            gold_weight, silver_weight, bronze_weight, rare_slots, min_rating, guaranteed_specials, store_group,
            include_general_pool, allowed_team_ids, category_chances, promo_codes)
        VALUES (next_id, 'store', true, pack.name, pack.bio, 50000, 0, 10,
            100, 0, 0, 10, 75, 0, 'special',
            true,
            ARRAY(SELECT DISTINCT t.native_team_id FROM ultimateteam.player_card_definitions p
                  JOIN ultimateteam.teams t ON t.team_id = p.team_id
                  JOIN ultimateteam.leagues l ON l.league_id = p.league_id
                  WHERE t.native_team_id IS NOT NULL
                    AND CASE WHEN pack.exclude THEN l.native_league_id <> ALL (pack.leagues) AND l.native_league_id <> 2118
                             ELSE l.native_league_id = ANY (pack.leagues) END
                  ORDER BY 1),
            coalesce(template.category_chances, '{"totw": 0.10, "other_promo": 0.12, "toty": 0.02, "icon": 0}'::jsonb),
            template.promo_codes);
    END LOOP;

    -- ------------------------------------------------------------ 2. Flashback Pack
    IF NOT EXISTS (SELECT 1 FROM ultimateteam.store_packs WHERE name = 'Flashback Pack') THEN
        SELECT greatest(
            coalesce((SELECT max(pack_id) FROM ultimateteam.store_packs), 0),
            coalesce((SELECT max(pack_id) FROM ultimateteam.owned_legacy_pack_definitions), 0),
            coalesce((SELECT max(offer_id) FROM ultimateteam.token_store_listings), 0)) + 1 INTO next_id;
        INSERT INTO ultimateteam.store_packs(pack_id, kind, enabled, name, bio, price, points_price, size,
            gold_weight, silver_weight, bronze_weight, rare_slots, min_rating, store_group, admin_only,
            include_general_pool, resource_pool, category_chances)
        VALUES (next_id, 'store', true, 'Flashback Pack', 'One guaranteed Flashback player.', 100000, 0, 1,
            100, 0, 0, 1, 0, 'special', false,
            false, 'flashbacks', '{}'::jsonb);
    END IF;

    -- ------------------------------------------------------------ 3. Pro Card Pack (SBC reward only)
    SELECT pack_id INTO pro_pack FROM ultimateteam.store_packs WHERE name = 'Pro Card Pack' AND resource_pool = 'pro_cards'
    ORDER BY pack_id LIMIT 1;
    IF pro_pack IS NULL THEN
        SELECT greatest(
            coalesce((SELECT max(pack_id) FROM ultimateteam.store_packs), 0),
            coalesce((SELECT max(pack_id) FROM ultimateteam.owned_legacy_pack_definitions), 0),
            coalesce((SELECT max(offer_id) FROM ultimateteam.token_store_listings), 0)) + 1 INTO pro_pack;
        INSERT INTO ultimateteam.store_packs(pack_id, kind, enabled, name, bio, price, points_price, size,
            gold_weight, silver_weight, bronze_weight, rare_slots, min_rating, store_group, admin_only,
            include_general_pool, resource_pool, category_chances)
        VALUES (pro_pack, 'store', false, 'Pro Card Pack', 'One random 99 Pro card.', 0, 0, 1,
            100, 0, 0, 1, 0, 'special', true,
            false, 'pro_cards', '{}'::jsonb);
    END IF;

    -- ------------------------------------------------------------ 4. the account SBCs: six lines at most, harder
    -- (PLAYERS is not a shown line; every other rule below is one.)
    UPDATE ultimateteam.sbc_sets SET definition = jsonb_set(jsonb_set(jsonb_set(jsonb_set(definition,
        '{description}', to_jsonb('Four Chelsea, three Liverpool and an Egyptian star. Reward: one Prime Icon Pack.'::text)),
        '{challenges,0,description}', to_jsonb('At least 1 Egyptian, 4 Chelsea and 3 Liverpool players; no more than 4 from one club; squad rating 87; chemistry 97.'::text)),
        '{challenges,0,difficulty}', '5'::jsonb),
        '{challenges,0,requirements}', jsonb_build_object('rules', jsonb_build_array(
            jsonb_build_object('type', 'PLAYERS', 'attributes', jsonb_build_object('min', 11, 'max', 11)),
            jsonb_build_object('type', 'NATION_PLAYERS', 'attributes', jsonb_build_object('nationId', 111, 'selectionName', 'Egypt', 'min', 1)),
            jsonb_build_object('type', 'CLUB_PLAYERS', 'attributes', jsonb_build_object('clubId', 5, 'selectionName', 'Chelsea', 'min', 4)),
            jsonb_build_object('type', 'CLUB_PLAYERS', 'attributes', jsonb_build_object('clubId', 9, 'selectionName', 'Liverpool', 'min', 3)),
            jsonb_build_object('type', 'SAME_CLUB', 'attributes', jsonb_build_object('max', 4)),
            jsonb_build_object('type', 'RATING', 'attributes', jsonb_build_object('min', 87)),
            jsonb_build_object('type', 'CHEMISTRY', 'attributes', jsonb_build_object('min', 97)))))
    WHERE set_key = 'AR_KEVIN';

    UPDATE ultimateteam.sbc_sets SET definition = jsonb_set(jsonb_set(jsonb_set(jsonb_set(definition,
        '{description}', to_jsonb('A Chilean, two Brazilians and two Spaniards, every player from a different club. Reward: one Prime Icon Pack.'::text)),
        '{challenges,0,description}', to_jsonb('At least 1 Chilean, 2 Brazilian and 2 Spanish players; no two players from the same club; squad rating 89; chemistry 97.'::text)),
        '{challenges,0,difficulty}', '5'::jsonb),
        '{challenges,0,requirements}', jsonb_build_object('rules', jsonb_build_array(
            jsonb_build_object('type', 'PLAYERS', 'attributes', jsonb_build_object('min', 11, 'max', 11)),
            jsonb_build_object('type', 'NATION_PLAYERS', 'attributes', jsonb_build_object('nationId', 55, 'selectionName', 'Chile', 'min', 1)),
            jsonb_build_object('type', 'NATION_PLAYERS', 'attributes', jsonb_build_object('nationId', 54, 'selectionName', 'Brazil', 'min', 2)),
            jsonb_build_object('type', 'NATION_PLAYERS', 'attributes', jsonb_build_object('nationId', 45, 'selectionName', 'Spain', 'min', 2)),
            jsonb_build_object('type', 'SAME_CLUB', 'attributes', jsonb_build_object('max', 1)),
            jsonb_build_object('type', 'RATING', 'attributes', jsonb_build_object('min', 89)),
            jsonb_build_object('type', 'CHEMISTRY', 'attributes', jsonb_build_object('min', 97)))))
    WHERE set_key = 'AR_KXYN';

    UPDATE ultimateteam.sbc_sets SET definition = jsonb_set(jsonb_set(jsonb_set(jsonb_set(definition,
        '{description}', to_jsonb('Three Manchester United, three Real Madrid and two Juventus (Piemonte Calcio) players with a Palestinian. Reward: one Prime Icon Pack.'::text)),
        '{challenges,0,description}', to_jsonb('At least 1 Palestinian, 3 Manchester United, 3 Real Madrid and 2 Juventus (Piemonte Calcio) players; squad rating 89; chemistry 90.'::text)),
        '{challenges,0,difficulty}', '5'::jsonb),
        '{challenges,0,requirements}', jsonb_build_object('rules', jsonb_build_array(
            jsonb_build_object('type', 'PLAYERS', 'attributes', jsonb_build_object('min', 11, 'max', 11)),
            jsonb_build_object('type', 'NATION_PLAYERS', 'attributes', jsonb_build_object('nationId', 180, 'selectionName', 'Palestine', 'min', 1)),
            jsonb_build_object('type', 'CLUB_PLAYERS', 'attributes', jsonb_build_object('clubId', 11, 'selectionName', 'Manchester United', 'min', 3)),
            jsonb_build_object('type', 'CLUB_PLAYERS', 'attributes', jsonb_build_object('clubId', 243, 'selectionName', 'Real Madrid', 'min', 3)),
            jsonb_build_object('type', 'CLUB_PLAYERS', 'attributes', jsonb_build_object('clubId', 114153, 'selectionName', 'Piemonte Calcio (Juventus)', 'min', 2)),
            jsonb_build_object('type', 'RATING', 'attributes', jsonb_build_object('min', 89)),
            jsonb_build_object('type', 'CHEMISTRY', 'attributes', jsonb_build_object('min', 90)))))
    WHERE set_key = 'AR_RAGEED';

    -- ------------------------------------------------------------ 5. Pro Player SBC
    INSERT INTO ultimateteam.sbc_sets(set_key, definition) VALUES
    ('AR_PRO_CARD', jsonb_build_object(
        'id', 'AR_PRO_CARD', 'tabId', 8, 'name', 'Pro Player', 'repeatable', false, 'state', 'available',
        'description', 'An elite squad for one of the developers'' 99 Pro cards. Reward: one Pro Card Pack.',
        'rewards', jsonb_build_object('entries', jsonb_build_array(jsonb_build_object('type', 'PACK',
            'attributes', jsonb_build_object('packId', pro_pack, 'name', 'Pro Card Pack', 'count', 1)))),
        'challenges', jsonb_build_array(jsonb_build_object(
            'id', 'AR_PRO_CARD_SQUAD', 'number', 1, 'order', 1, 'name', 'Pro Player', 'difficulty', 5, 'formation', 'f442',
            'description', 'No more than 2 players from one club; squad rating 90; chemistry 100.',
            'rewards', jsonb_build_object('entries', jsonb_build_array()),
            'requirements', jsonb_build_object('rules', jsonb_build_array(
                jsonb_build_object('type', 'PLAYERS', 'attributes', jsonb_build_object('min', 11, 'max', 11)),
                jsonb_build_object('type', 'SAME_CLUB', 'attributes', jsonb_build_object('max', 2)),
                jsonb_build_object('type', 'RATING', 'attributes', jsonb_build_object('min', 90)),
                jsonb_build_object('type', 'CHEMISTRY', 'attributes', jsonb_build_object('min', 100))))))))
    ON CONFLICT (set_key) DO NOTHING;
    INSERT INTO ultimateteam.sbc_live(set_key, enabled) VALUES ('AR_PRO_CARD', true) ON CONFLICT (set_key) DO NOTHING;
END $$;

SELECT set_config('ultimateteam.content_publish', '', true);
INSERT INTO ultimateteam.schema_migrations(version) VALUES(191);
