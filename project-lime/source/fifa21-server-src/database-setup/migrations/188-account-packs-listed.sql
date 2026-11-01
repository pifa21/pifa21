-- The Anti Revival account packs of migration 181 (kxyn, Rageed and kevin Pack) were created switched on but without the
-- store listing flag (migration 132: a pack is sold when it is listed and switched on; the operator panel's listing reads
-- store_listed). They sell in the Promo tab already; this makes the panel's listing agree. Packs only: no club data.
SET CONSTRAINTS ALL IMMEDIATE;
SELECT set_config('ultimateteam.content_publish', 'on', true);
UPDATE ultimateteam.store_packs SET store_listed = true
WHERE kind = 'store' AND name IN ('kxyn Pack', 'Rageed Pack', 'kevin Pack') AND store_listed IS NULL AND enabled;
SELECT set_config('ultimateteam.content_publish', '', true);
INSERT INTO ultimateteam.schema_migrations(version) VALUES(188);
