-- The AI seller's card set under the owner's revised D2 and D7 (2026-10-28), built 2026-10-29: it may list competition base cards
-- (47/48/52/53) and cards above the old rating ceiling, and any other special card once its promo has first gone live. So
-- aiListings.maxRatingSchedule (D7's 84, then 83) is removed, and 47/48/52/53 join aiListings.rareflags while that still holds
-- the old [0, 1]; an operator's own list stays. Start-up adds the new keys (aiListings.listingWeights, promoPricing) from the
-- bundled file.
SELECT set_config('ultimateteam.content_publish', 'on', true);
DELETE FROM ultimateteam.content_rules
WHERE file = 'market' AND path ->> 0 = 'aiListings' AND path ->> 1 = 'maxRatingSchedule';
INSERT INTO ultimateteam.content_rules(file, path, value, ordinal)
SELECT 'market', jsonb_build_array('aiListings', 'rareflags', 1 + i), to_jsonb(flag),
    (SELECT max(ordinal) FROM ultimateteam.content_rules WHERE file = 'market') + i
FROM unnest(ARRAY[47, 48, 52, 53]) WITH ORDINALITY AS added(flag, i)
WHERE (SELECT array_agg(value ORDER BY (path ->> 2)::int) FROM ultimateteam.content_rules
       WHERE file = 'market' AND path ->> 0 = 'aiListings' AND path ->> 1 = 'rareflags') = ARRAY['0'::jsonb, '1'::jsonb];
UPDATE ultimateteam.content_rules
SET value = to_jsonb(replace(value #>> '{}',
        'It lists only tradeable base cards of the rareflags named: never a special, a competition base card (47/48/52/53, owner decision D2), or a grant-only, Pro, custom or reward-only card. No card is rated above the ceiling of maxRatingSchedule: the latest entry whose from has passed, else the first (owner decision D7: 84 in the test week, 83 from public launch).',
        'Which cards it lists (owner, revised D2 and D7, 2026-10-28): every tradeable card of the rareflags named (base cards and the competition base cards 47/48/52/53), at any rating, and any other special card once its promo has first gone live (its earliest enabled event, or an Icon tier''s earliest rotation; the default Icon tier always), staying after the promo ends; never a grant-only, Pro, custom or reward-only card, and never a promo card before its promo has been live. listingWeights sets how often a card is listed against the others (silver from 65, gold from 75): more for the cards players search for most, and some for every card (defaults of 2026-10-29). A promo card''s price follows promoPricing.')),
    updated_at = now()
WHERE file = 'market' AND path = '["_aiListingsComment"]'::jsonb AND strpos(value #>> '{}', 'maxRatingSchedule') > 0;
SELECT set_config('ultimateteam.content_publish', '', true);

INSERT INTO ultimateteam.schema_migrations(version) VALUES(217);
