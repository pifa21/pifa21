-- Squad Battles' generated 4-4-2 (rules/squad_battles.json slotPositions) listed its full-backs and wide midfielders left first,
-- while FIFA's own f442 slot order (chemistry.json, and Draft's formations) is right first: GK, RB, RCB, LCB, LB, RM, RCM, LCM,
-- LM, RS, LS. So preset opponents fielded a left-back at right-back and so on. Starters 1 and 4, and 5 and 8, swap here, but
-- only while all eight rows still hold the old defaults; an operator's own slots stay as they are.
SELECT set_config('ultimateteam.content_publish', 'on', true);
WITH old(path, value) AS (VALUES
    ('["slotPositions",1,0]'::jsonb, '"LB"'::jsonb), ('["slotPositions",1,1]', '"LWB"'),
    ('["slotPositions",4,0]', '"RB"'), ('["slotPositions",4,1]', '"RWB"'),
    ('["slotPositions",5,0]', '"LM"'), ('["slotPositions",5,1]', '"LW"'),
    ('["slotPositions",8,0]', '"RM"'), ('["slotPositions",8,1]', '"RW"')),
swap(path, value) AS (VALUES
    ('["slotPositions",1,0]'::jsonb, '"RB"'::jsonb), ('["slotPositions",1,1]', '"RWB"'),
    ('["slotPositions",4,0]', '"LB"'), ('["slotPositions",4,1]', '"LWB"'),
    ('["slotPositions",5,0]', '"RM"'), ('["slotPositions",5,1]', '"RW"'),
    ('["slotPositions",8,0]', '"LM"'), ('["slotPositions",8,1]', '"LW"'))
UPDATE ultimateteam.content_rules r SET value = swap.value, updated_at = now()
FROM swap
WHERE r.file = 'squad_battles' AND r.path = swap.path
  AND (SELECT count(*) FROM ultimateteam.content_rules c JOIN old ON c.path = old.path AND c.value = old.value WHERE c.file = 'squad_battles') = 8;
UPDATE ultimateteam.content_rules
SET value = to_jsonb(replace(value #>> '{}',
        '(11 starters, 12 substitutes).',
        '(11 starters, 12 substitutes). The starters follow FIFA''s own f442 slot order (chemistry.json: GK, RB, RCB, LCB, LB, RM, RCM, LCM, LM, RS, LS), right side first; until migration 185 the full-backs and wide midfielders were the other way round.')),
    updated_at = now()
WHERE file = 'squad_battles' AND path = '["_squadComment"]'::jsonb AND strpos(value #>> '{}', 'f442 slot order') = 0;
SELECT set_config('ultimateteam.content_publish', '', true);

INSERT INTO ultimateteam.schema_migrations(version) VALUES(185);
