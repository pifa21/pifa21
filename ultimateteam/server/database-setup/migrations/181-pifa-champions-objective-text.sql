-- Rename the visible competition brand in existing objective copy. Change only
-- the original phrase, so separately edited goals, rewards and surrounding
-- operator-written text remain intact. Fresh databases use rules/objectives.json.
SELECT set_config('ultimateteam.content_publish', 'on', true);
UPDATE ultimateteam.content_rules
SET value = to_jsonb(replace(value #>> '{}', 'FUT Champions', 'PIFA Champions')),
    updated_at = now()
WHERE file = 'objectives'
  AND jsonb_typeof(value) = 'string'
  AND path ->> (jsonb_array_length(path) - 1) IN ('title', 'subTitle', 'name', 'description')
  AND strpos(value #>> '{}', 'FUT Champions') > 0;
SELECT set_config('ultimateteam.content_publish', '', true);
INSERT INTO ultimateteam.schema_migrations(version) VALUES(181);
