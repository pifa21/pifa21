-- Portable clubs (owner, 2026-10-16): each Anti Revival player keeps one main club, carried by their own launcher from host
-- to host, so the same account is the same club whether they host or join. club_sync records, per club on this host, which
-- portable copy it holds: the copy's lineage (sync_id), its generation (raised each time this host's copy changes and is
-- saved back to the player), the version id of that exact copy (random, so two hosts never mistake their own changes for
-- the same version), and the fingerprint of this host's rows at that moment (to see whether the club changed here
-- since). Additive only: a new table; no existing row is read or changed.
SET CONSTRAINTS ALL IMMEDIATE;

CREATE TABLE IF NOT EXISTS ultimateteam.club_sync (
    club_id     bigint PRIMARY KEY REFERENCES ultimateteam.clubs(id) ON DELETE CASCADE,
    sync_id     text    NOT NULL,
    generation  bigint  NOT NULL CHECK (generation >= 0),
    version     text    NOT NULL,
    fingerprint text    NOT NULL,
    synced_at   bigint  NOT NULL,
    source      text
);

INSERT INTO ultimateteam.schema_migrations(version) VALUES(190);
