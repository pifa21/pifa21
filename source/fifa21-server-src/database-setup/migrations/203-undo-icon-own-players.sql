-- Anti Revival (owner request, 2026-10-30), FIFA 21, release 3.0.41: undo migration 202.
-- 202 put the 45 added Custom Icons on reused low-rated players' rows; in game their cards then showed those players'
-- faces and no name (owner screenshots 2026-10-29). Each Icon card goes back to its stand-in (asset id) and to the
-- footballer of the card it is built on, as before 202; references to the Icon footballers move back with it.
-- Clubs, items and squads are not changed: a squad that already holds the stand-in keeps its Icon entry as it is, and a
-- Draft run's seen list only drops a duplicate. The 45 footballer rows stay (catalog rows are undeletable), unreferenced.
-- Replay-safe: only Icons still on their own row change.
SET CONSTRAINTS ALL DEFERRED;
SELECT set_config('ultimateteam.content_publish', 'on', true);
CREATE TEMP TABLE icon_revert(resource_id bigint, stand_in bigint, player_id bigint, base_resource bigint) ON COMMIT DROP;
INSERT INTO icon_revert VALUES
    (251892636, 234396, 251737, 234396),
    (251866836, 242019, 247059, 242019),
    (251882570, 224330, 251738, 224330),
    (251847836, 189596, 251741, 189596),
    (251835884, 177644, 251734, 177644),
    (251902930, 244690, 252422, 244690),
    (251889780, 231540, 251730, 231540),
    (251875378, 217138, 247066, 217138),
    (251851598, 193358, 251740, 193358),
    (251891319, 233079, 197797, 233079),
    (251873767, 215527, 197751, 215527),
    (251878230, 219990, 204001, 16997206),
    (251895869, 237629, 241317, 17014845),
    (251876863, 218623, 255615, 16995839),
    (251909543, 251303, 257523, 17028519),
    (251862732, 204492, 257694, 204492),
    (251882824, 224584, 257936, 17001800),
    (251835923, 177683, 259186, 177683),
    (251847355, 189115, 260623, 16966331),
    (251839965, 181725, 260635, 181725),
    (251850881, 192641, 261566, 192641),
    (235048421, 167397, 203998, 167397),
    (251849211, 190971, 243112, 190971),
    (251868690, 210450, 246410, 210450),
    (251886333, 228093, 248226, 228093),
    (251790980, 132740, 253966, 33687172),
    (251900186, 241946, 255336, 241946),
    (251828837, 170597, 255551, 170597),
    (251864206, 205966, 255553, 16983182),
    (251892611, 234371, 257493, 17011587),
    (251900147, 241907, 257686, 241907),
    (251887828, 229588, 257693, 229588),
    (251833332, 175092, 258005, 175092),
    (251913774, 255534, 258682, 255534),
    (251868499, 210259, 258837, 210259),
    (251901812, 243572, 259297, 243572),
    (251913351, 255111, 259651, 255111),
    (251856539, 198299, 260398, 198299),
    (251899736, 241496, 260469, 241496),
    (251880703, 222463, 260699, 222463),
    (251897258, 239018, 260938, 239018),
    (251857379, 199139, 261677, 199139),
    (251902501, 244261, 203995, 244261),
    (251854312, 196072, 203996, 196072),
    (251852260, 194020, 203999, 194020);
CREATE TEMP TABLE icon_moves ON COMMIT DROP AS
SELECT d.definition_id, p.footballer_id AS own_fid, bp.footballer_id AS base_fid
FROM icon_revert i
JOIN ultimateteam.item_definitions d ON d.family_id = 1 AND d.native_resource_id = i.resource_id
JOIN ultimateteam.player_card_definitions p ON p.definition_id = d.definition_id
JOIN ultimateteam.footballers f ON f.footballer_id = p.footballer_id AND f.native_footballer_id = i.player_id
JOIN ultimateteam.item_definitions bd ON bd.family_id = 1 AND bd.native_resource_id = i.base_resource
JOIN ultimateteam.player_card_definitions bp ON bp.definition_id = bd.definition_id
WHERE bp.footballer_id <> p.footballer_id;
DELETE FROM ultimateteam.draft_seen_footballers s USING icon_moves m
WHERE s.footballer_id = m.own_fid
  AND EXISTS (SELECT 1 FROM ultimateteam.draft_seen_footballers b WHERE b.run_id = s.run_id AND b.footballer_id = m.base_fid);
UPDATE ultimateteam.draft_seen_footballers s SET footballer_id = m.base_fid FROM icon_moves m WHERE s.footballer_id = m.own_fid;
UPDATE ultimateteam.draft_picks s SET footballer_id = m.base_fid FROM icon_moves m WHERE s.footballer_id = m.own_fid;
UPDATE ultimateteam.draft_choices s SET footballer_id = m.base_fid FROM icon_moves m WHERE s.footballer_id = m.own_fid;
UPDATE ultimateteam.squad_players s SET footballer_id = m.base_fid FROM icon_moves m
WHERE s.footballer_id = m.own_fid
  AND NOT EXISTS (SELECT 1 FROM ultimateteam.squad_players b WHERE b.squad_id = s.squad_id AND b.footballer_id = m.base_fid);
UPDATE ultimateteam.player_card_definitions p SET footballer_id = m.base_fid FROM icon_moves m WHERE p.definition_id = m.definition_id;
UPDATE ultimateteam.item_definitions d SET native_asset_id = i.stand_in
FROM icon_revert i WHERE d.family_id = 1 AND d.native_resource_id = i.resource_id AND d.native_asset_id = i.player_id;
DROP TABLE icon_moves, icon_revert;
-- 3.0.40's rules/cards.json key addedIconRows (start-up filling never removes a stored key; this server refuses it).
DELETE FROM ultimateteam.content_rules WHERE file = 'cards' AND path->>0 = 'addedIconRows';
SELECT set_config('ultimateteam.content_publish', '', true);
INSERT INTO ultimateteam.schema_migrations(version) VALUES(203);
