-- Anti Revival (owner request, 2026-10-31), FIFA 21, release 3.1.10: "Delete and remove all the custom Icons you previously
-- created, like Hassan, because they're still showing up in my squad." The 57 old Custom Icons (FIFA's Icon design,
-- rules customCards.icons + iconsMore) leave every club: owned cards, their squad places (left empty), saved SBC slots and
-- active transfer listings. No pack, pick or reward hands them out any more (the Custom Icons pick sells the green AR Icons,
-- customCards.iconVersions). The catalog rows stay (undeletable), unowned. Replay-safe.
SET CONSTRAINTS ALL DEFERRED;
CREATE TEMP TABLE old_icon_defs ON COMMIT DROP AS
SELECT definition_id FROM ultimateteam.item_definitions
WHERE family_id = 1 AND native_resource_id IN (251811319, 251658490, 251892636, 251866836, 251668775, 251882570, 251847836, 251835884, 251667254, 251841517, 251658281, 251659419, 234922260, 251712290, 251902930, 251889780, 251875378, 251851598, 251891319, 251873767, 251878230, 251895869, 251876863, 251909543, 251862732, 251882824, 251835923, 251847355, 251839965, 251850881, 235048421, 251849211, 251868690, 251886333, 251790980, 251900186, 251828837, 251864206, 251892611, 251900147, 251798473, 251836464, 251887828, 251833332, 251913774, 251868499, 251901812, 251831971, 251913351, 251856539, 251899736, 251880703, 251897258, 251857379, 251902501, 251854312, 251852260);
CREATE TEMP TABLE old_icon_items ON COMMIT DROP AS
SELECT i.id, i.club_id, i.native_item_id FROM ultimateteam.items i JOIN old_icon_defs USING (definition_id);

UPDATE ultimateteam.market_listings l SET state = 'cancelled'
FROM old_icon_items g
WHERE l.kind = 'player' AND l.state = 'active' AND l.seller_club_id = g.club_id AND l.seller_item_id = g.native_item_id;
DELETE FROM ultimateteam.sbc_squad_items s USING old_icon_items g WHERE s.club_id = g.club_id AND s.native_item_id = g.native_item_id;
CREATE TEMP TABLE old_icon_slots ON COMMIT DROP AS
SELECT s.id FROM ultimateteam.squad_players s
WHERE s.item_id IN (SELECT id FROM old_icon_items) OR s.definition_id IN (SELECT definition_id FROM old_icon_defs);
DELETE FROM ultimateteam.squad_roles WHERE squad_player_id IN (SELECT id FROM old_icon_slots);
DELETE FROM ultimateteam.squad_players WHERE id IN (SELECT id FROM old_icon_slots);
DELETE FROM ultimateteam.items WHERE id IN (SELECT id FROM old_icon_items);
DROP TABLE old_icon_slots, old_icon_items, old_icon_defs;
INSERT INTO ultimateteam.schema_migrations(version) VALUES(210);
