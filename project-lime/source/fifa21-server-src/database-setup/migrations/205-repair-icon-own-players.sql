-- Anti Revival (owner request, 2026-10-31), FIFA 21, release 3.0.43. Replay-safe.
-- Migration 203 recognised only the rows 3.0.40 used for the 45 added Custom Icons; a host that ran 3.1.x (another
-- migration 202) kept its Icons on their own footballers, and a guest's club was then refused ("squad player ...
-- definition does not declare footballer ..."). Here every Icon card goes back to its stand-in (asset) and to the
-- footballer of the card it is built on, whatever rows were used; squads, Draft runs and picks follow. A squad that holds
-- both the Icon and its stand-in player (possible only while the Icons had their own footballers) keeps the stand-in and
-- its Icon slot is emptied; the Icon card itself stays in the club. Nothing else a club owns changes.
SET CONSTRAINTS ALL DEFERRED;
SELECT set_config('ultimateteam.content_publish', 'on', true);

CREATE TEMP TABLE icon_fix(resource_id bigint, stand_in bigint, base_resource bigint) ON COMMIT DROP;
INSERT INTO icon_fix VALUES
    (251892636, 234396, 234396),
    (251866836, 242019, 242019),
    (251882570, 224330, 224330),
    (251847836, 189596, 189596),
    (251835884, 177644, 177644),
    (251902930, 244690, 244690),
    (251889780, 231540, 231540),
    (251875378, 217138, 217138),
    (251851598, 193358, 193358),
    (251891319, 233079, 233079),
    (251873767, 215527, 215527),
    (251878230, 219990, 16997206),
    (251895869, 237629, 17014845),
    (251876863, 218623, 16995839),
    (251909543, 251303, 17028519),
    (251862732, 204492, 204492),
    (251882824, 224584, 17001800),
    (251835923, 177683, 177683),
    (251847355, 189115, 16966331),
    (251839965, 181725, 181725),
    (251850881, 192641, 192641),
    (235048421, 167397, 167397),
    (251849211, 190971, 190971),
    (251868690, 210450, 210450),
    (251886333, 228093, 228093),
    (251790980, 132740, 33687172),
    (251900186, 241946, 241946),
    (251828837, 170597, 170597),
    (251864206, 205966, 16983182),
    (251892611, 234371, 17011587),
    (251900147, 241907, 241907),
    (251887828, 229588, 229588),
    (251833332, 175092, 175092),
    (251913774, 255534, 255534),
    (251868499, 210259, 210259),
    (251901812, 243572, 243572),
    (251913351, 255111, 255111),
    (251856539, 198299, 198299),
    (251899736, 241496, 241496),
    (251880703, 222463, 222463),
    (251897258, 239018, 239018),
    (251857379, 199139, 199139),
    (251902501, 244261, 244261),
    (251854312, 196072, 196072),
    (251852260, 194020, 194020);

CREATE TEMP TABLE icon_moves ON COMMIT DROP AS
SELECT d.definition_id, p.footballer_id AS own_fid, bp.footballer_id AS base_fid
FROM icon_fix i
JOIN ultimateteam.item_definitions d ON d.family_id = 1 AND d.native_resource_id = i.resource_id
JOIN ultimateteam.player_card_definitions p ON p.definition_id = d.definition_id
JOIN ultimateteam.item_definitions bd ON bd.family_id = 1 AND bd.native_resource_id = i.base_resource
JOIN ultimateteam.player_card_definitions bp ON bp.definition_id = bd.definition_id
WHERE bp.footballer_id <> p.footballer_id;

-- Squad entries still on an Icon footballer (left by 203 where the squad also held the stand-in, or on a 3.1.x host).
CREATE TEMP TABLE icon_slot_drop ON COMMIT DROP AS
SELECT s.id FROM ultimateteam.squad_players s
JOIN ultimateteam.player_card_definitions p ON p.definition_id = s.definition_id
JOIN ultimateteam.item_definitions d ON d.definition_id = s.definition_id AND d.family_id = 1
JOIN icon_fix i ON i.resource_id = d.native_resource_id
JOIN ultimateteam.item_definitions bd ON bd.family_id = 1 AND bd.native_resource_id = i.base_resource
JOIN ultimateteam.player_card_definitions bp ON bp.definition_id = bd.definition_id
WHERE s.footballer_id <> bp.footballer_id
  AND EXISTS (SELECT 1 FROM ultimateteam.squad_players b WHERE b.squad_id = s.squad_id AND b.id <> s.id AND b.footballer_id = bp.footballer_id);
DELETE FROM ultimateteam.squad_roles WHERE squad_player_id IN (SELECT id FROM icon_slot_drop);
DELETE FROM ultimateteam.squad_players WHERE id IN (SELECT id FROM icon_slot_drop);

DELETE FROM ultimateteam.draft_seen_footballers s USING icon_moves m WHERE s.footballer_id = m.own_fid
  AND EXISTS (SELECT 1 FROM ultimateteam.draft_seen_footballers b WHERE b.run_id = s.run_id AND b.footballer_id = m.base_fid);
UPDATE ultimateteam.draft_seen_footballers s SET footballer_id = m.base_fid FROM icon_moves m WHERE s.footballer_id = m.own_fid;
UPDATE ultimateteam.draft_picks s SET footballer_id = m.base_fid FROM icon_moves m WHERE s.footballer_id = m.own_fid;
UPDATE ultimateteam.draft_choices s SET footballer_id = m.base_fid FROM icon_moves m WHERE s.footballer_id = m.own_fid;
UPDATE ultimateteam.squad_players s SET footballer_id = m.base_fid FROM icon_moves m WHERE s.footballer_id = m.own_fid;
UPDATE ultimateteam.player_card_definitions p SET footballer_id = m.base_fid FROM icon_moves m WHERE p.definition_id = m.definition_id;
-- Squad entries of an Icon card that still name another footballer than the card (the 203 leftover) follow the card.
UPDATE ultimateteam.squad_players s SET footballer_id = p.footballer_id
FROM ultimateteam.player_card_definitions p, ultimateteam.item_definitions d, icon_fix i
WHERE p.definition_id = s.definition_id AND d.definition_id = s.definition_id AND d.family_id = 1
  AND i.resource_id = d.native_resource_id AND s.footballer_id <> p.footballer_id;
UPDATE ultimateteam.item_definitions d SET native_asset_id = i.stand_in FROM icon_fix i
WHERE d.family_id = 1 AND d.native_resource_id = i.resource_id AND d.native_asset_id <> i.stand_in;
DELETE FROM ultimateteam.content_rules WHERE file = 'cards' AND path->>0 = 'addedIconRows';

SELECT set_config('ultimateteam.content_publish', '', true);
INSERT INTO ultimateteam.schema_migrations(version) VALUES(205);
