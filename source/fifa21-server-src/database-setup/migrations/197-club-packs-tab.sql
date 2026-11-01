-- Anti Revival (owner request, 2026-10-26), FIFA 21, release 3.0.27. Replay-safe; nothing a club owns is changed.
-- The Tifo, My Stadium, Club Identity, Consumables and Managers packs go back to their own Store tab (store_section
-- 'tokens', as before migration 196). FIFA 21 labels that tab with FUT_STORE_CAT_KITS_NAME, which it has no text for, so
-- the tab name shows raw; the owner prefers the packs in their own tab.
SELECT set_config('ultimateteam.content_publish', 'on', true);

UPDATE ultimateteam.store_packs SET store_section = 'tokens'
WHERE kind = 'store' AND coalesce(store_listed, false) AND store_section IS NULL
  AND name IN ('Club Identity Pack', 'My Stadium Pack', 'Tifo Pack', 'Consumables Pack', 'Managers Pack');

SELECT set_config('ultimateteam.content_publish', '', true);
INSERT INTO ultimateteam.schema_migrations(version) VALUES(197);
