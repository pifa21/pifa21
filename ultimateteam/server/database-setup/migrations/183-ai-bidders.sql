-- AI bidders (rules/market.json aiBidders, 2026-10-29): rival bids on AI listings near their end. An AI bid holds no coins, so it
-- is stored with no bidding club. Active listings kept the rule that a bid always names its club; an AI listing an AI bidder
-- leads is now the one exception. A player listing still never holds a bid without a club. Start-up adds the aiBidders rules
-- from the bundled file.
ALTER TABLE ultimateteam.market_listings DROP CONSTRAINT lfv4_ck_market_listings_active_bid;
ALTER TABLE ultimateteam.market_listings
    ADD CONSTRAINT lfv4_ck_market_listings_active_bid CHECK (state <> 'active' OR current_bid = 0 OR bidder_club_id IS NOT NULL OR kind = 'ai');

INSERT INTO ultimateteam.schema_migrations(version) VALUES(183);
