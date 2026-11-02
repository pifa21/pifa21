using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Aurora21.UltimateTeam.Core.Data;
using Aurora21.UltimateTeam.Core.Data.Records;
using Aurora21.UltimateTeam.Core.Rules;
using Xunit;

namespace Aurora21.UltimateTeam.Tests.Api;

/// <summary>
/// The AI seller's promo cards (owner, 2026-10-28; built 2026-10-29): a promo's cards are never listed before it first goes live,
/// stay after it ends, and are priced at a launch premium that halves every promoPricing.halfLifeDays from that day. Cards are
/// listed by aiListings.listingWeights.
/// </summary>
public sealed class AiListableTests
{
    private static readonly DateTimeOffset Launch = DateTimeOffset.Parse("2026-10-11T12:00:00Z");

    /// <summary>Rulebreakers Team 1 goes live for a week from <see cref="Launch"/>.</summary>
    private const string RulebreakersWeek = """
        INSERT INTO ultimateteam.promo_events(code, name, enabled, starts_at, ends_at)
        VALUES ('rb_listing_test', 'Rulebreakers listing test', true, '2026-10-11T12:00:00Z', '2026-10-18T12:00:00Z');
        INSERT INTO ultimateteam.promo_event_promos(event_id, promo_id)
        SELECT promo_event.event_id, promo.promo_id FROM ultimateteam.promo_events promo_event CROSS JOIN ultimateteam.promos promo
        WHERE promo_event.code = 'rb_listing_test' AND promo.code = 'rulebreakers_team_1';
        """;

    [Fact]
    public void APromoLaunchPremiumHalvesEachHalfLifeAfterItsHold()
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        var pricing = rt.Game.Rules.Market.PromoPricing;
        Assert.Equal(25, pricing.HalfLifeDays);
        Assert.Equal(4, pricing.Factor("rulebreakers_team_1", false, 0));
        Assert.Equal(2.5, pricing.Factor("rulebreakers_team_1", false, 25), 9);
        Assert.Equal(1.75, pricing.Factor("rulebreakers_team_1", false, 50), 9);
        Assert.Equal(8, pricing.Factor("team_of_the_year", false, 0));
        Assert.Equal(1.25, pricing.Factor("totw_7", false, 25), 9);
        // An Icon tier holds its launch price for its hold, then falls the same way.
        Assert.Equal(4, pricing.Factor("prime_icons", true, 30));
        Assert.Equal(2.5, pricing.Factor("prime_icons", true, 49 + 25), 9);
        Assert.InRange(pricing.Factor("rulebreakers_team_1", false, 365), 1, 1.001);
    }

    [Fact]
    public void APromosCardsAreListedOnlyOnceItHasGoneLiveAndStayAfterItEndsAtAFallingPremium()
    {
        using var rt = TestRuntime.Create(time: new TestRuntime.FixedTime(Launch.ToUnixTimeSeconds()), marketTarget: 0, seedSql: RulebreakersWeek);
        var snapshot = rt.Game.Live.Current;
        var promoId = snapshot.Catalog.Promos.Single(promo => promo.Code == "rulebreakers_team_1").PromoId;
        var members = snapshot.Catalog.PromoCards.Where(member => member.PromoId == promoId).Select(member => member.PlayerCardDefinitionId).ToHashSet();
        var cards = snapshot.Catalog.Definitions.Where(definition => members.Contains(definition.DefinitionId) && definition.NativeResourceId is not null)
            .Select(definition => definition.NativeResourceId!.Value.Value)
            .Where(id => rt.Game.Players.Find(id) is { IsSpecial: true } meta && !meta.Bool("untradeable") && !rt.Game.Cards.IsGrantOnly(id))
            .ToList();
        Assert.NotEmpty(cards);
        var card = cards[0];
        Assert.Equal(Launch.UtcDateTime, snapshot.PromoAvailability.LaunchOf(snapshot.Catalog.ResolveDefinition(2021, 1, new NativeResourceId(card))!.DefinitionId)!.FirstLive);

        var market = rt.Fut.Market;
        Assert.DoesNotContain(card, market.AiListable(Launch.AddSeconds(-1).ToUnixTimeSeconds()));
        Assert.Contains(card, market.AiListable(Launch.ToUnixTimeSeconds()));
        Assert.Contains(card, market.AiListable(Launch.AddDays(60).ToUnixTimeSeconds()));

        var meta = rt.Game.Players.Find(card)!;
        var settled = rt.Game.Rules.Market.FairValueFor(card, meta.Rating, meta.Rareflag, meta.IsSpecial);
        Assert.Equal((long)Math.Round(settled * 4.0), market.MarketValue(card, meta, Launch.ToUnixTimeSeconds()));
        Assert.Equal((long)Math.Round(settled * 2.5), market.MarketValue(card, meta, Launch.AddDays(25).ToUnixTimeSeconds()));
        // A base card is at its settled value whatever the day.
        var (baseCard, baseMeta) = rt.Game.Players.Entries.First(entry => entry.Value.Rareflag == 1 && entry.Value.Rating >= 80);
        Assert.Equal(rt.Game.Rules.Market.FairValueFor(baseCard, baseMeta.Rating, baseMeta.Rareflag, false), market.MarketValue(baseCard, baseMeta, Launch.ToUnixTimeSeconds()));
    }

    /// <summary>Seeded listings follow listingWeights: a gold rare card is listed about three times as often as a bronze one.</summary>
    [Fact]
    public void SeededListingsFavourTheCardsPlayersSearchForMost()
    {
        using var rt = TestRuntime.Create(time: new TestRuntime.FixedTime(Launch.ToUnixTimeSeconds()), marketTarget: 4_000);
        var weights = rt.Game.Rules.Market.AiListings.ListingWeights;
        string Kind(long id)
        {
            var meta = rt.Game.Players.Find(id)!;
            return meta.IsSpecial ? "special" : meta.Rating >= 75 ? (meta.Rareflag == 1 ? "goldRare" : "gold") : meta.Rating >= 65 ? "silver" : "bronze";
        }
        var cardsByKind = rt.Fut.Market.AiListable(rt.Game.NowSeconds).GroupBy(Kind).ToDictionary(group => group.Key, group => group.Count());
        while (rt.Fut.Market.SeedAiListings() > 0) { }
        var listings = rt.Game.Store().ActiveMarketListings().Where(listing => listing.Kind == MarketListingKind.Ai).ToList();
        Assert.Equal(4_000, listings.Count);
        var perCard = listings.GroupBy(listing => Kind(listing.ResourceId))
            .ToDictionary(group => group.Key, group => group.Count() / (double)cardsByKind[group.Key]);
        Assert.InRange(perCard["goldRare"] / perCard["bronze"], weights.GoldRare / weights.Bronze * 0.75, weights.GoldRare / weights.Bronze * 1.25);
        Assert.InRange(perCard["gold"] / perCard["silver"], weights.Gold / weights.Silver * 0.75, weights.Gold / weights.Silver * 1.25);
    }

    /// <summary>
    /// Migration 217 on an older database: the rating ceiling goes, and 47/48/52/53 join the rarities while they are still the old
    /// [0, 1]; an operator's own list stays. The rules then load with the new keys start-up adds.
    /// </summary>
    [Fact]
    public async Task TheUpgradeDropsTheCeilingAndAddsCompetitionCardsOnlyToTheOldDefaultRarities()
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        long[] Rareflags() => rt.Game.InUnit(work => work.QueryAsync("""
            SELECT (value #>> '{}')::bigint FROM ultimateteam.content_rules
            WHERE file = 'market' AND path ->> 0 = 'aiListings' AND path ->> 1 = 'rareflags' ORDER BY (path ->> 2)::int
            """, row => row.GetInt64(0))).ToArray();
        long Ceiling() => rt.Game.InUnit(work => work.ScalarAsync<long>(
            "SELECT count(*) FROM ultimateteam.content_rules WHERE file = 'market' AND path ->> 1 = 'maxRatingSchedule'"));
        void Downgrade(params long[] rareflags) => rt.Game.InUnit(work => work.ExecuteAsync($"""
            SELECT set_config('ultimateteam.content_publish', 'on', true);
            DELETE FROM ultimateteam.content_rules WHERE file = 'market' AND path ->> 0 = 'aiListings' AND path ->> 1 IN ('rareflags', 'maxRatingSchedule', 'listingWeights');
            DELETE FROM ultimateteam.content_rules WHERE file = 'market' AND path ->> 0 IN ('promoPricing', '_promoPricingComment');
            INSERT INTO ultimateteam.content_rules(file, path, value, ordinal)
            SELECT 'market', jsonb_build_array('aiListings', 'rareflags', i - 1), to_jsonb(flag), 100000 + i
            FROM unnest(ARRAY[{string.Join(",", rareflags)}]::bigint[]) WITH ORDINALITY AS d(flag, i);
            INSERT INTO ultimateteam.content_rules(file, path, value, ordinal) VALUES
                ('market', '["aiListings","maxRatingSchedule",0,"from"]', '"2026-01-01T00:00:00Z"', 100100),
                ('market', '["aiListings","maxRatingSchedule",0,"maxRating"]', '84', 100101);
            DELETE FROM ultimateteam.schema_migrations WHERE version >= 217;
            """));
        await using var source = NpgsqlDataSource.Create(rt.ConnectionString);

        Downgrade(0, 1);
        Assert.Equal(2, Ceiling());
        await RelationalSchemaBootstrap.InstallForRuntimeAsync(source);
        Assert.Equal(0, Ceiling());
        Assert.Equal(new long[] { 0, 1, 47, 48, 52, 53 }, Rareflags());
        var market = rt.Game.InUnit(async work =>
        {
            await RuleRows.FillAsync(work, GameRules.ReadFiles(rt.Game.Paths.DataRoot), NullLogger.Instance);
            return RulesJson.Deserialize<MarketRules>((await RuleRows.DocumentsAsync(work))["market"], "market rules in the test database");
        });
        Assert.Equal(25, market.PromoPricing.HalfLifeDays);
        Assert.Equal(3, market.AiListings.ListingWeights.GoldRare);

        Downgrade(1);
        await RelationalSchemaBootstrap.InstallForRuntimeAsync(source);
        Assert.Equal(new long[] { 1 }, Rareflags());
        Assert.Equal(0, Ceiling());
    }
}
