-- Anti Revival (owner request, 2026-10-31), FIFA 21, release 3.0.41. Replay-safe; nothing a club owns is changed.
-- The 95 Ribéry AR Red card (resource 251814856, migration 199) plays for FC Bayern (team 21, Bundesliga 19), as his
-- picture shows, not Fiorentina; his SBC asks for 2 FC Bayern players instead of 2 Fiorentina players.
SET CONSTRAINTS ALL DEFERRED;
SELECT set_config('ultimateteam.content_publish', 'on', true);

UPDATE ultimateteam.player_card_definitions p
SET team_id = (SELECT team_id FROM ultimateteam.teams WHERE native_team_id = 21 ORDER BY team_id LIMIT 1),
    league_id = (SELECT league_id FROM ultimateteam.leagues WHERE native_league_id = 19 ORDER BY league_id LIMIT 1)
FROM ultimateteam.item_definitions d
WHERE d.definition_id = p.definition_id AND d.family_id = 1 AND d.native_resource_id = 251814856 AND p.team_id = (SELECT team_id FROM ultimateteam.teams WHERE native_team_id = 110374 ORDER BY team_id LIMIT 1);

UPDATE ultimateteam.sbc_sets
SET definition = replace(replace(definition::text,
        '"clubId": 110374, "selectionName": "Fiorentina"', '"clubId": 21, "selectionName": "FC Bayern"'),
        'at least 2 Fiorentina players', 'at least 2 FC Bayern players')::jsonb
WHERE set_key = 'AR_CUSTOM_251814856' AND definition::text LIKE '%"clubId": 110374%';

SELECT set_config('ultimateteam.content_publish', '', true);
INSERT INTO ultimateteam.schema_migrations(version) VALUES(204);
