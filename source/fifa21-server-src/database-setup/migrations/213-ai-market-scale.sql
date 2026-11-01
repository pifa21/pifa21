-- The AI market at up to 200,000 listings (owner, 2026-10-29; measured in todo.md, "Prototype measured").
-- Listing lengths: rules/market.json aiListings.durations (FUT's 1 hour to 3 days, by weight) replaces durationsSeconds
-- (30 minutes to 6 hours, equal odds). The old rows are removed here; start-up adds the new keys (durations, purgeAfterSeconds,
-- purgePerPass, listings.searchTotalLimit) from the bundled file. The old ceiling and top-up are raised only where they still
-- hold the old defaults, and an AI market already switched on is raised to the new ceiling; one switched off stays off.
SELECT set_config('ultimateteam.content_publish', 'on', true);
DELETE FROM ultimateteam.content_rules
WHERE file = 'market' AND path ->> 0 = 'aiListings' AND path ->> 1 = 'durationsSeconds';
UPDATE ultimateteam.content_rules SET value = '200000'::jsonb, updated_at = now()
WHERE file = 'market' AND path = '["aiListings","maxTarget"]'::jsonb AND value = '5000'::jsonb;
UPDATE ultimateteam.content_rules SET value = '350'::jsonb, updated_at = now()
WHERE file = 'market' AND path = '["aiListings","maxPerTopUp"]'::jsonb AND value = '250'::jsonb;
UPDATE ultimateteam.content_rules SET value = '200000'::jsonb, updated_at = now()
WHERE file = 'market' AND path = '["aiListings","target"]'::jsonb
  AND jsonb_typeof(value) = 'number' AND (value #>> '{}')::numeric > 0 AND (value #>> '{}')::numeric < 200000;
UPDATE ultimateteam.content_rules
SET value = to_jsonb(replace(value #>> '{}',
        'Start and Buy Now prices are drawn around the fair value; durations are picked from durationsSeconds.',
        'Start and Buy Now prices are drawn around the fair value. Each listing''s length is drawn from durations by weight (owner, 2026-10-29: FUT''s 1 hour to 3 days; half of new listings last 3 hours or less, and of the listings live at once about 1 in 5 ends within 3 hours and about 1 in 5 has more than a day left). A finished AI listing that nobody bid on or watches is deleted purgeAfterSeconds after it ended, at most purgePerPass a pass.')),
    updated_at = now()
WHERE file = 'market' AND path = '["_aiListingsComment"]'::jsonb AND strpos(value #>> '{}', 'durationsSeconds') > 0;
UPDATE ultimateteam.content_rules
SET value = to_jsonb(replace(value #>> '{}',
        'searches and watchlists page with these defaults and limits.',
        'searches and watchlists page with these defaults and limits. A search counts its matches only up to searchTotalLimit (or one past the page it returns), so a search over the whole market stays cheap.')),
    updated_at = now()
WHERE file = 'market' AND path = '["_listingsComment"]'::jsonb AND strpos(value #>> '{}', 'searchTotalLimit') = 0;
SELECT set_config('ultimateteam.content_publish', '', true);

-- Searches that one league, nation, club or card narrows: the paged search walks these in end-time order. Searches with no
-- such filter use (state, end_time).
CREATE INDEX IF NOT EXISTS market_listings_active_league ON ultimateteam.market_listings (league_id, end_time) WHERE state = 'active';
CREATE INDEX IF NOT EXISTS market_listings_active_nation ON ultimateteam.market_listings (nation_id, end_time) WHERE state = 'active';
CREATE INDEX IF NOT EXISTS market_listings_active_team ON ultimateteam.market_listings (team_id, end_time) WHERE state = 'active';
CREATE INDEX IF NOT EXISTS market_listings_active_asset ON ultimateteam.market_listings (asset_id) WHERE state = 'active';
CREATE INDEX IF NOT EXISTS market_listings_active_resource ON ultimateteam.market_listings (resource_id) WHERE state = 'active';
-- The purge of finished AI listings.
CREATE INDEX IF NOT EXISTS market_listings_finished_ai ON ultimateteam.market_listings (end_time)
    WHERE kind = 'ai' AND state IN ('expired', 'cancelled');

INSERT INTO ultimateteam.schema_migrations(version) VALUES(213);
