-- Anti Revival (owner, 2026-10-17): every name a player or the operator sees says Anti Revival, never Aurora. The bundled
-- rules say so from this release; databases made earlier stored the old texts, so the same words are replaced there:
-- string values of content_rules (objective, group and season names, gift messages, the market's AI seller name) and
-- store pack names and descriptions. Protocol names (the X-Aurora21-* headers, Aurora21-*.exe) are not visible and stay.
SET CONSTRAINTS ALL IMMEDIATE;
SELECT set_config('ultimateteam.content_publish', 'on', true);

UPDATE ultimateteam.content_rules
SET value = to_jsonb(replace(replace(replace(replace(value #>> '{}', 'Aurora21 Player', 'Anti Revival Player'),
        'Aurora 21''s', 'Anti Revival''s'), 'Aurora 21', 'Anti Revival'), 'Aurora Tokens', 'FIFA Points')),
    updated_at = now()
WHERE jsonb_typeof(value) = 'string'
  AND (value #>> '{}' LIKE '%Aurora 21%' OR value #>> '{}' LIKE '%Aurora21 Player%' OR value #>> '{}' LIKE '%Aurora Tokens%');

UPDATE ultimateteam.store_packs
SET name = replace(replace(name, 'Aurora 21', 'Anti Revival'), 'Aurora Tokens', 'FIFA Points'),
    bio = replace(replace(bio, 'Aurora 21', 'Anti Revival'), 'Aurora Tokens', 'FIFA Points')
WHERE name LIKE '%Aurora%' OR bio LIKE '%Aurora 21%' OR bio LIKE '%Aurora Tokens%';

SELECT set_config('ultimateteam.content_publish', '', true);
INSERT INTO ultimateteam.schema_migrations(version) VALUES(194);
