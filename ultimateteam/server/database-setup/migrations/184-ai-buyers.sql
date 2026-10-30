-- AI buyers (rules/market.json aiBuyers, 2026-10-29, off by default): they buy players' listings priced near value, paying the
-- seller from no club. Such a sale has no buying club, so a logged trade may name none. The closed listing keeps no bidder too;
-- the active-bid check (migration 183) only covers active listings. Start-up adds the aiBuyers rules from the bundled file.
ALTER TABLE ultimateteam.market_trades ALTER COLUMN buyer_club_id DROP NOT NULL;

INSERT INTO ultimateteam.schema_migrations(version) VALUES(184);
