-- The Rageed Icon still showed "Cristiano Ronaldo" in FIFA 21 after migration 184 (owner, 2026-10-15). FIFA names a card from
-- its own roster by the player part of the card's resource id (the low 24 bits: a FIFA 21 Icon's resource, R9 Ronaldo's
-- 37576, is his roster player id), not by its asset id or the names the server sends. Resource 251679041 is
-- 15 x 2^24 + 20801, Cristiano Ronaldo's player id. The card now has resource 251958241 = 15 x 2^24 + 300001: a player part
-- no FIFA 21 roster player has (the roster ends near 260 000; no card or asset in the catalogue uses it), so FIFA has no
-- roster name for it and uses the name the server sends with special cards: Rageed.
-- Only the definition row holds the resource id; owned copies, squad slots and the Rageed Card pack refer to the
-- definition, so every copy a club owns becomes the new id with it. Nothing else changes: no club, item, squad, coin or
-- progress row is touched. The portrait moves with it (custom-playerheads/p251958241.dds), as do custom-players.json
-- (SHA-256 below), rules/cards.json's grant-only list and the pack's named pool (ResourcePools.RageedCardResourceId).
SET CONSTRAINTS ALL IMMEDIATE;
SELECT set_config('ultimateteam.content_publish', 'on', true);

UPDATE ultimateteam.item_definitions SET native_resource_id = 251958241
WHERE family_id = 1 AND native_resource_id = 251679041
  AND NOT EXISTS (SELECT 1 FROM ultimateteam.item_definitions WHERE family_id = 1 AND native_resource_id = 251958241);

UPDATE ultimateteam.player_card_traits t SET source_sha256 = '94e779e5c707343fab172d2607b42dc42dddeb48aee56afab88ddfb385db3366'
FROM ultimateteam.item_definitions d
WHERE d.definition_id = t.definition_id AND d.family_id = 1 AND d.native_resource_id = 251958241;

SELECT set_config('ultimateteam.content_publish', '', true);
INSERT INTO ultimateteam.schema_migrations(version) VALUES(185);
