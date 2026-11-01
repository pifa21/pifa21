-- Migration 185 gave the Rageed Icon a resource id whose player part (300001) no FIFA 21 roster player has. FIFA 21 then
-- showed the card with no name and the default silhouette and never asked the server for its portrait (owner, 2026-10-15,
-- host log: no /fut/playerheads request for 251958241). FIFA takes a player card's name and its portrait slot only from
-- its own installed roster, by that player part; it does not use the names the server sends for players. The owner chose
-- the working card back: resource 251679041 (15 x 2^24 + 20801), which shows the Icon design and the owner's portrait,
-- with the roster's name for 20801. Only the definition row holds the resource id; nothing a club owns, no squad, coin or
-- progress row is touched. Cristiano Ronaldo's own cards are not changed. custom-players.json, rules/cards.json, the
-- pack's pool and the portrait file (custom-playerheads/p251679041.dds) move back with it.
SET CONSTRAINTS ALL IMMEDIATE;
SELECT set_config('ultimateteam.content_publish', 'on', true);

UPDATE ultimateteam.item_definitions SET native_resource_id = 251679041
WHERE family_id = 1 AND native_resource_id = 251958241
  AND NOT EXISTS (SELECT 1 FROM ultimateteam.item_definitions WHERE family_id = 1 AND native_resource_id = 251679041);

UPDATE ultimateteam.player_card_traits t SET source_sha256 = 'c9496e860755d546962c6648a98681bb4fe8fdae341a5b0cc25c92df9784425d'
FROM ultimateteam.item_definitions d
WHERE d.definition_id = t.definition_id AND d.family_id = 1 AND d.native_resource_id = 251679041;

SELECT set_config('ultimateteam.content_publish', '', true);
INSERT INTO ultimateteam.schema_migrations(version) VALUES(187);
