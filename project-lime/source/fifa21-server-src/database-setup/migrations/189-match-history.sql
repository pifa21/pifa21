-- Match history for the launcher's Overview (owner, 2026-10-15): one row per club per settled match, written by the match
-- end (MatchService.EndMatchAsync) from what FIFA reported and the server settled: the competition (rivals,
-- weekend_league = FUT Champions, squad_battles, or friendly for any other match), the score, the settled outcome, the
-- opponent (online matches: its persona, club and the name it played under) and this club's scorers. Nothing earlier
-- than this migration can be recovered (the server kept no per-match scores before), so the history starts here.
-- Additive only: a new table; no existing row is read or changed. A club reset does not clear it (it is not one of the
-- club's game-state tables); deleting the club row does.
SET CONSTRAINTS ALL IMMEDIATE;

CREATE TABLE IF NOT EXISTS ultimateteam.match_history (
    id                bigserial PRIMARY KEY,
    club_id           bigint  NOT NULL REFERENCES ultimateteam.clubs(id) ON DELETE CASCADE,
    match_key         text    NOT NULL,
    played_at         bigint  NOT NULL,
    mode              text    NOT NULL CHECK (mode IN ('rivals', 'weekend_league', 'squad_battles', 'friendly')),
    end_reason        text    NOT NULL,
    goals_for         integer NOT NULL CHECK (goals_for >= 0),
    goals_against     integer NOT NULL CHECK (goals_against >= 0),
    outcome           text    NOT NULL CHECK (outcome IN ('win', 'draw', 'loss')),
    opponent_persona  bigint,
    opponent_club_id  bigint,
    opponent_name     text,
    scorers           jsonb   NOT NULL DEFAULT '[]'::jsonb,
    CONSTRAINT match_history_one_per_match UNIQUE (club_id, match_key)
);
CREATE INDEX IF NOT EXISTS match_history_club_played ON ultimateteam.match_history(club_id, played_at DESC);

INSERT INTO ultimateteam.schema_migrations(version) VALUES(189);
