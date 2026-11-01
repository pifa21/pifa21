-- Anti Revival, FIFA 21, release 3.0.44. Replay-safe.
-- Club copies exported before catalogue corrections can retain the old footballer on squad-player rows. Keep the
-- selected card, but make each saved squad row agree with the current card definition so the club invariant and sync work.
SET CONSTRAINTS ALL DEFERRED;

-- If normalization would put two slots on the same footballer, preserve an already-canonical slot (or the earliest
-- slot when both are stale), and keep any player role attached to the surviving slot.
CREATE TEMP TABLE squad_reference_duplicates ON COMMIT DROP AS
WITH normalized AS (
    SELECT s.id, s.squad_id, p.footballer_id AS current_footballer_id,
           first_value(s.id) OVER (
               PARTITION BY s.squad_id, p.footballer_id
               ORDER BY (s.footballer_id = p.footballer_id) DESC, s.slot_index, s.id
           ) AS keep_id,
           count(*) OVER (PARTITION BY s.squad_id, p.footballer_id) AS duplicate_count
    FROM ultimateteam.squad_players s
    JOIN ultimateteam.player_card_definitions p ON p.definition_id = s.definition_id
)
SELECT id, keep_id FROM normalized WHERE duplicate_count > 1 AND id <> keep_id;
UPDATE ultimateteam.squad_roles r SET squad_player_id = d.keep_id
FROM squad_reference_duplicates d WHERE r.squad_player_id = d.id;
DELETE FROM ultimateteam.squad_players s USING squad_reference_duplicates d WHERE s.id = d.id;

UPDATE ultimateteam.squad_players s
SET footballer_id = p.footballer_id
FROM ultimateteam.player_card_definitions p
WHERE p.definition_id = s.definition_id
  AND s.footballer_id <> p.footballer_id;
INSERT INTO ultimateteam.schema_migrations(version) VALUES(206);
