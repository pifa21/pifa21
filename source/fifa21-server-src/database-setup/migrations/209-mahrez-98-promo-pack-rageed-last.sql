-- Anti Revival (owner request, 2026-10-31), FIFA 21, release 3.1.4. Replay-safe; nothing a club owns is lost.
-- 1. Mahrez (251862725, AR Red) is a 98: face stats [95, 92, 94, 99, 47, 75], every outfield attribute +5 (at most 99).
-- 2. The 81+ Promo Player Pick becomes a regular pack: "81+ Promo Pack", 24 players rated 81 or higher (same price and odds).
-- 3. The Rageed SBC is the last tile of its tab (SbcService: listLast).
SET CONSTRAINTS ALL DEFERRED;
SELECT set_config('ultimateteam.content_publish', 'on', true);

UPDATE ultimateteam.player_card_definitions p SET rating = 98, custom_card_label = '98 Mahrez AR Red',
    face_slot_0 = 95, face_slot_1 = 92, face_slot_2 = 94, face_slot_3 = 99, face_slot_4 = 47, face_slot_5 = 75,
    acceleration = least(99, acceleration + 5),
    sprint_speed = least(99, sprint_speed + 5),
    positioning = least(99, positioning + 5),
    finishing = least(99, finishing + 5),
    shot_power = least(99, shot_power + 5),
    long_shots = least(99, long_shots + 5),
    volleys = least(99, volleys + 5),
    penalties = least(99, penalties + 5),
    vision = least(99, vision + 5),
    crossing = least(99, crossing + 5),
    free_kick_accuracy = least(99, free_kick_accuracy + 5),
    short_passing = least(99, short_passing + 5),
    long_passing = least(99, long_passing + 5),
    curve = least(99, curve + 5),
    agility = least(99, agility + 5),
    balance = least(99, balance + 5),
    reactions = least(99, reactions + 5),
    ball_control = least(99, ball_control + 5),
    dribbling = least(99, dribbling + 5),
    composure = least(99, composure + 5),
    interceptions = least(99, interceptions + 5),
    heading_accuracy = least(99, heading_accuracy + 5),
    marking = least(99, marking + 5),
    standing_tackle = least(99, standing_tackle + 5),
    sliding_tackle = least(99, sliding_tackle + 5),
    jumping = least(99, jumping + 5),
    stamina = least(99, stamina + 5),
    strength = least(99, strength + 5),
    aggression = least(99, aggression + 5)
FROM ultimateteam.item_definitions d
WHERE d.definition_id = p.definition_id AND d.family_id = 1 AND d.native_resource_id = 251862725 AND p.rating < 98;

UPDATE ultimateteam.store_packs SET name = '81+ Promo Pack', player_pick_count = 0, size = 24, rare_slots = 24,
    bio = 'A pack of 24 players rated 81 or higher. Any card can appear: Team of the Week, event promos and Team of the Year.'
WHERE name = '81+ Promo Player Pick';

UPDATE ultimateteam.sbc_sets SET definition = definition || '{"listLast": true}'::jsonb
WHERE set_key = 'AR_RAGEED' AND NOT (definition ? 'listLast');

SELECT set_config('ultimateteam.content_publish', '', true);
INSERT INTO ultimateteam.schema_migrations(version) VALUES(209);
