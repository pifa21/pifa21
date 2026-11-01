-- Anti Revival (owner request, 2026-10-31), FIFA 21, release 3.0.46. Replay-safe; nothing a club owns is changed.
-- "If you can't add the Icons properly with their correct names, remove the custom Icons": FIFA 21 names a card only from
-- its own player list, so the 57 Custom Icons show their stand-in's name. The Custom Icons pick (the only way to get them)
-- leaves the Store (store_listed and enabled false, as migration 199 retired the league packs). Icon cards and unopened
-- Custom Icons packs a club already owns are kept and still open.
UPDATE ultimateteam.store_packs SET store_listed = false, enabled = false WHERE name = 'Custom Icons' AND (store_listed OR enabled);
INSERT INTO ultimateteam.schema_migrations(version) VALUES(207);
