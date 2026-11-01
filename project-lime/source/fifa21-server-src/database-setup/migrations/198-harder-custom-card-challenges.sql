-- Anti Revival (owner request, 2026-10-26), FIFA 21, release 3.0.28. Replay-safe; nothing a club owns is changed.
-- The Custom Card Challenges (group 40, rules key customCardGroups, migration 196) get harder targets. Start-up never changes
-- a stored rule value, so the stored targets are raised here (never lowered; an objective a club already claimed stays
-- claimed). The new Elite Custom Challenges (group 41) come with the bundled rules under the new key challengeGroups.
SELECT set_config('ultimateteam.content_publish', 'on', true);

UPDATE ultimateteam.content_rules target
SET value = to_jsonb(v.goal), updated_at = now()
FROM (VALUES (4001, 3), (4002, 5), (4003, 3), (4004, 8), (4005, 8), (4006, 8)) AS v(objective, goal),
     ultimateteam.content_rules idrow
WHERE idrow.file = 'objectives' AND idrow.path->>0 = 'customCardGroups' AND jsonb_array_length(idrow.path) = 5
  AND idrow.path->>4 = 'id' AND idrow.value = to_jsonb(v.objective)
  AND target.file = 'objectives' AND target.path = jsonb_set(idrow.path, '{4}', '"target"')
  AND jsonb_typeof(target.value) = 'number' AND (target.value #>> '{}')::bigint < v.goal;

SELECT set_config('ultimateteam.content_publish', '', true);
INSERT INTO ultimateteam.schema_migrations(version) VALUES(198);
