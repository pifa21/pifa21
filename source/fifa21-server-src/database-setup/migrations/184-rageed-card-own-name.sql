-- The custom Icon of migration 183 (resource 251679041) showed "Cristiano Ronaldo" in FIFA 21 (owner, 2026-10-15): FIFA names
-- a card from its own roster by the card's asset id when that asset is a roster player, and 183 built the card on Cristiano
-- Ronaldo's asset 20801. FIFA's Icons are built on Icon assets that have no roster entry, so FIFA shows the name the
-- server sends with every special card (NativeItems.NameFields). The card now uses such an asset: Eusébio's Icon asset
-- 190049 (Portugal), with that Icon's footballer, and is named "Rageed". Its resource id, rating, position, nation,
-- Icon card type, stats, portrait (custom-playerheads/p251679041.dds) and the Rageed Card pack are unchanged, as is
-- every copy a club already owns (an item refers to the definition, not to an asset). Eusébio's own cards are untouched.
-- custom-players.json holds the same change (SHA-256 below).
SET CONSTRAINTS ALL IMMEDIATE;
SELECT set_config('ultimateteam.content_publish', 'on', true);

UPDATE ultimateteam.item_definitions SET native_asset_id = 190049, display_name = 'Rageed'
WHERE family_id = 1 AND native_resource_id = 251679041;

UPDATE ultimateteam.player_card_definitions p
SET footballer_id = (SELECT e.footballer_id FROM ultimateteam.player_card_definitions e
                     JOIN ultimateteam.item_definitions ed ON ed.definition_id = e.definition_id
                     WHERE ed.family_id = 1 AND ed.native_resource_id = 242519),
    first_name_override = 'Rageed', last_name_override = 'Rageed', common_name_override = 'Rageed',
    custom_card_label = '99 Rageed Icon'
FROM ultimateteam.item_definitions d
WHERE d.definition_id = p.definition_id AND d.family_id = 1 AND d.native_resource_id = 251679041;

UPDATE ultimateteam.player_card_traits t SET source_native_player_id = 190049,
    source_sha256 = 'c9496e860755d546962c6648a98681bb4fe8fdae341a5b0cc25c92df9784425d'
FROM ultimateteam.item_definitions d
WHERE d.definition_id = t.definition_id AND d.family_id = 1 AND d.native_resource_id = 251679041;

SELECT set_config('ultimateteam.content_publish', '', true);
INSERT INTO ultimateteam.schema_migrations(version) VALUES(184);
