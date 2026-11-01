-- Anti Revival account packs in the Store's Promo section (store_group 'special'), FIFA 21 edition. Each draws ten
-- Rare Gold players (75+) from FIFA 21's own card catalogue, limited by the existing pack
-- filters (migration 042) on the cards' "nation" / "teamid" values. The ids are FIFA 21's, read from its players.json:
--   kxyn Pack    nations: Argentina 52, Bolivia 53, Brazil 54, Chile 55, Colombia 56, Ecuador 57, Paraguay 58,
--                Peru 59, Uruguay 60, Venezuela 61 (South America).
--   Rageed Pack  clubs: Manchester United 11, Sporting CP 237, Real Madrid 243, Juventus = Piemonte Calcio 114153
--                (FIFA 21 holds no Juventus licence and has no card at club 45).
--   kevin Pack   clubs: Chelsea 5, FC Barcelona 241, Liverpool 9.
-- No slot is forced special: FIFA 21's promos follow the content schedule, so on some days these clubs have no available
-- promo card and a forced slot would make the pack fail to open. Instead every rare slot has a 12% Team of the Week chance
-- (pack odds v3, migration 119); a slot whose row has no eligible card falls back to a standard Gold Rare. A pack that already exists by name (an earlier
-- run, or an operator who made one) is kept as it is; new ones take the id after every pack, owned definition and
-- Token Store offer, as migration 154 does.
SET CONSTRAINTS ALL IMMEDIATE;
SELECT set_config('ultimateteam.content_publish', 'on', true);

DO $$
DECLARE
    pack record;
    next_id bigint;
BEGIN
    FOR pack IN
        SELECT * FROM (VALUES
            ('kxyn Pack', 'Ten Rare Gold players from Chile, Brazil and the rest of South America, with a boosted in-form chance.',
             NULL::bigint[], ARRAY[52,53,54,55,56,57,58,59,60,61]::bigint[]),
            ('Rageed Pack', 'Ten Rare Gold players from Manchester United, Sporting CP, Juventus (Piemonte Calcio) and Real Madrid, with a boosted in-form chance.',
             ARRAY[11,237,114153,243]::bigint[], NULL::bigint[]),
            ('kevin Pack', 'Ten Rare Gold players from Chelsea, Barcelona and Liverpool, with a boosted in-form chance.',
             ARRAY[5,241,9]::bigint[], NULL::bigint[])
        ) AS v(name, bio, team_ids, nations)
    LOOP
        CONTINUE WHEN EXISTS (SELECT 1 FROM ultimateteam.store_packs WHERE name = pack.name);
        SELECT greatest(
            coalesce((SELECT max(pack_id) FROM ultimateteam.store_packs), 0),
            coalesce((SELECT max(pack_id) FROM ultimateteam.owned_legacy_pack_definitions), 0),
            coalesce((SELECT max(offer_id) FROM ultimateteam.token_store_listings), 0)) + 1 INTO next_id;
        INSERT INTO ultimateteam.store_packs(pack_id, kind, enabled, name, bio, price, points_price, size,
            gold_weight, silver_weight, bronze_weight, rare_slots, min_rating, guaranteed_specials, store_group,
            include_general_pool, allowed_team_ids, allowed_nations, category_chances)
        VALUES (next_id, 'store', true, pack.name, pack.bio, 50000, 0, 10,
            100, 0, 0, 10, 75, 0, 'special',
            true, pack.team_ids, pack.nations, '{"totw": 0.12, "icon": 0}'::jsonb);
    END LOOP;
END $$;

INSERT INTO ultimateteam.schema_migrations(version) VALUES(181);
