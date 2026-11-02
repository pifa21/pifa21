using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Aurora21.UltimateTeam.Core.Data;
using Aurora21.UltimateTeam.Core.Data.Repositories;
using Aurora21.UltimateTeam.Core.Helpers;
using Aurora21.UltimateTeam.Core.Rules;
using Aurora21.UltimateTeam.Core.Services.Market;
using Aurora21.UltimateTeam.Core.Web;
using Xunit;

namespace Aurora21.UltimateTeam.Tests.Api;

/// <summary>
/// The AI market at up to 200,000 listings (owner, 2026-10-29; migration 213): listing lengths drawn by weight from FUT's
/// durations, a purge of finished AI listings, and a search whose total stops counting at a limit.
/// </summary>
public sealed class AiMarketScaleTests
{
    private const long Now = 1_792_400_000;

    [Fact]
    public void AiListingLengthsAreFutDurationsWithAboutOneInFiveEndingSoonAndOneInFiveLasting()
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        var market = rt.Game.Rules.Market;
        var ai = market.AiListings;
        Assert.All(ai.Durations, duration => Assert.Contains(duration.Seconds, market.Listings.Durations));

        // Of the listings live at once, one of length d spends min(t, d) of its life with t or less left.
        double Live(Func<long, double> part) =>
            ai.Durations.Sum(duration => duration.Weight * part(duration.Seconds)) / ai.Durations.Sum(duration => duration.Weight * duration.Seconds);
        Assert.InRange(Live(seconds => Math.Min(3 * 3600, seconds)), 0.15, 0.25);
        Assert.InRange(Live(seconds => Math.Max(0, seconds - 86400)), 0.15, 0.25);

        var random = GameRandom.Seeded("ai-market-scale-test", 1);
        var draws = Enumerable.Range(0, 20_000).Select(_ => ai.DrawDuration(random)).ToList();
        var weights = ai.Durations.Sum(duration => duration.Weight);
        foreach (var duration in ai.Durations)
        {
            var share = duration.Weight / weights;
            Assert.InRange(draws.Count(drawn => drawn == duration.Seconds) / (double)draws.Count, share - 0.02, share + 0.02);
        }

        // The top-up can hold the ceiling: listings added a second times their mean length.
        Assert.Equal(200_000, ai.MaxTarget);
        Assert.True(ai.MaxPerTopUp / (double)market.MaintenanceIntervalSeconds * ai.MeanDurationSeconds > ai.MaxTarget);
    }

    [Fact]
    public void SeededAiListingsTakeTheirLengthsFromTheRules()
    {
        using var rt = TestRuntime.Create(time: new TestRuntime.FixedTime(Now), marketTarget: 60);
        rt.Fut.Market.SeedAiListings();
        var lengths = rt.Game.Rules.Market.AiListings.Durations.Select(duration => duration.Seconds).ToHashSet();
        var listings = rt.Game.Store().ActiveMarketListings();
        Assert.Equal(60, listings.Count);
        Assert.All(listings, listing => Assert.Contains(listing.EndTime - listing.CreatedAt, lengths));
    }

    [Fact]
    public void AiPricesAreMostlyAroundValueWithSomeBargainsAndSomeOverpricedListings()
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        var ai = rt.Game.Rules.Market.AiListings;
        var bargain = ai.PriceOutliers.Single(outlier => outlier.Name == "bargain");
        var overpriced = ai.PriceOutliers.Single(outlier => outlier.Name == "overpriced");
        Assert.True(bargain.BuyNowFactor.Maximum < 1 && bargain.Share > 0);
        Assert.True(overpriced.BuyNowFactor.Minimum > ai.BuyNowFactor.Maximum && overpriced.Share > 0);

        var random = GameRandom.Seeded("ai-market-price-test", 1);
        var draws = Enumerable.Range(0, 20_000).Select(_ => ai.DrawPriceFactors(random).BuyNow).ToList();
        Assert.InRange(draws.Count(drawn => drawn == bargain.BuyNowFactor) / (double)draws.Count, bargain.Share - 0.01, bargain.Share + 0.01);
        Assert.InRange(draws.Count(drawn => drawn == overpriced.BuyNowFactor) / (double)draws.Count, overpriced.Share - 0.01, overpriced.Share + 0.01);
        Assert.InRange(draws.Count(drawn => drawn == ai.BuyNowFactor) / (double)draws.Count, 1 - bargain.Share - overpriced.Share - 0.015, 1 - bargain.Share - overpriced.Share + 0.015);
    }

    [Fact]
    public void SeededAiListingsSpreadAroundValueButNeverUnderTheirBoundsOrQuickSell()
    {
        using var rt = TestRuntime.Create(time: new TestRuntime.FixedTime(Now), marketTarget: 2_100);
        while (rt.Fut.Market.SeedAiListings() > 0)
        {
        }
        var market = rt.Game.Rules.Market;
        var listings = rt.Game.Store().ActiveMarketListings();
        Assert.Equal(2_100, listings.Count);
        var ratios = new List<double>();
        foreach (var listing in listings)
        {
            var meta = rt.Game.Players.Find(listing.ResourceId)!;
            var (low, high) = rt.Game.Cards.MarketPriceBounds(listing.ResourceId);
            Assert.InRange(listing.StartingBid, low, high);
            Assert.InRange(listing.BuyNow, listing.StartingBid, high);
            Assert.True(listing.StartingBid > rt.Game.Cards.DiscardValue(listing.ResourceId), $"trade {listing.TradeId} starts at or under quick sell");
            // Below gold, a card's bounds (raised above quick sell) can sit over its value, so only golds show the drawn spread.
            if (meta.Rating >= 75)
            {
                ratios.Add(listing.BuyNow / (double)market.FairValueFor(listing.ResourceId, meta.Rating, meta.Rareflag, meta.IsSpecial));
            }
        }
        // About a tenth are golds; their 5% bargains and 8% overpriced listings show up (the shares are checked on the draw above).
        Assert.True(ratios.Count >= 100, $"{ratios.Count} gold listings");
        Assert.Contains(ratios, ratio => ratio < 1);
        Assert.Contains(ratios, ratio => ratio >= 1.5);
        Assert.True(ratios.Count(ratio => ratio is >= 1 and < 1.5) / (double)ratios.Count > 0.7);
    }

    [Fact]
    public async Task MaintenancePurgesOnlyUnsoldUnwatchedAiListingsOnceTheyHaveBeenOverAWhile()
    {
        var clock = new TestRuntime.MovableTime(Now);
        using var rt = TestRuntime.Create(time: clock, marketTarget: 0);
        var ai = rt.Game.Rules.Market.AiListings;
        var plain = Enumerable.Range(0, 3).Select(index => InsertAi(rt, Now - 1, index)).ToList();
        var watched = InsertAi(rt, Now - 1, 3);
        var sold = InsertAi(rt, Now - 1, 4);
        var live = InsertAi(rt, Now + 3 * 86400, 5);
        var job = new MarketMaintenanceJob(rt.Fut);

        var first = await job.RunOnceAsync();
        Assert.Equal(5, first.Expired);
        Assert.Equal(0, first.Purged);
        rt.Game.InUnit(async work =>
        {
            await work.ExecuteAsync("INSERT INTO ultimateteam.market_watch(club_id, market_listing_id) VALUES(@club, @trade)", ("trade", watched));
            await work.ExecuteAsync("""
                UPDATE ultimateteam.market_listings SET state = 'closed', bidder_club_id = @club, current_bid = 500, sold_price = 500
                WHERE market_listing_id = @trade
                """, ("trade", sold));
        });

        clock.Now = Now + ai.PurgeAfterSeconds - 1;
        Assert.Equal(0, (await job.RunOnceAsync()).Purged);
        clock.Now = Now + ai.PurgeAfterSeconds;
        Assert.Equal(plain.Count, (await job.RunOnceAsync()).Purged);

        var store = rt.Game.Store();
        Assert.All(plain, trade => Assert.Null(store.MarketListing(trade)));
        Assert.Equal(MarketState.Expired, store.MarketListing(watched)!.State);
        Assert.Equal(MarketState.Closed, store.MarketListing(sold)!.State);
        Assert.Equal(MarketState.Active, store.MarketListing(live)!.State);
        Assert.Equal(0, rt.Game.InUnit(work => work.ScalarAsync<long>(
            "SELECT count(*) FROM ultimateteam.market_item_snapshots WHERE market_listing_id = ANY(@trades)", ("trades", plain.ToArray()))));
    }

    [Fact]
    public void SearchTotalStopsCountingAtItsLimitButAlwaysPassesThePage()
    {
        using var rt = TestRuntime.Create(time: new TestRuntime.FixedTime(Now), marketTarget: 0);
        for (var index = 0; index < 6; index++) InsertAi(rt, Now + 3600 + index, index);
        MarketListingPage Search(int offset, int limit, int totalLimit = int.MaxValue) => rt.Game.InUnit(work =>
            work.SearchMarketListingsAsync(new MarketListingQuery(-1, Now: Now, Offset: offset, Limit: limit, TotalLimit: totalLimit)));

        Assert.Equal(6, Search(0, 2).Total);
        var capped = Search(0, 2, totalLimit: 3);
        Assert.Equal(3, capped.Total);
        Assert.Equal(2, capped.Listings.Count);
        // Counting stops one past the page, so FIFA can tell that another page follows.
        Assert.Equal(5, Search(2, 2, totalLimit: 3).Total);
        Assert.Equal(6, Search(4, 2, totalLimit: 3).Total);
        Assert.Equal(Search(0, 6).Listings.Select(listing => listing.TradeId).Skip(2).Take(2), Search(2, 2, totalLimit: 3).Listings.Select(listing => listing.TradeId));
        Assert.Equal(6, rt.Fut.Market.Search(QueryString.Parse("num=2"))["total"].L());
    }

    [Fact]
    public async Task UpgradeReplacesTheOldLengthsAndRaisesTheDefaultsButKeepsOperatorValues()
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        // A database from before 213: the old lengths and defaults, an operator's own top-up and a switched-on AI market.
        rt.Game.InUnit(async work =>
        {
            await work.ExecuteAsync("""
                SELECT set_config('ultimateteam.content_publish','on',true);
                DELETE FROM ultimateteam.content_rules WHERE file='market' AND (
                    (path->>0='aiListings' AND path->>1 IN ('durations','purgeAfterSeconds','purgePerPass'))
                    OR path='["listings","searchTotalLimit"]'::jsonb);
                INSERT INTO ultimateteam.content_rules(file, path, value, ordinal)
                SELECT 'market', jsonb_build_array('aiListings','durationsSeconds',i-1), to_jsonb(seconds),
                    (SELECT max(ordinal) FROM ultimateteam.content_rules WHERE file='market') + i
                FROM unnest(ARRAY[1800,3600,7200,21600]) WITH ORDINALITY AS d(seconds, i);
                UPDATE ultimateteam.content_rules SET value='5000'::jsonb WHERE file='market' AND path='["aiListings","maxTarget"]'::jsonb;
                UPDATE ultimateteam.content_rules SET value='300'::jsonb WHERE file='market' AND path='["aiListings","maxPerTopUp"]'::jsonb;
                UPDATE ultimateteam.content_rules SET value='40'::jsonb WHERE file='market' AND path='["aiListings","target"]'::jsonb;
                DROP INDEX ultimateteam.market_listings_active_league;
                DELETE FROM ultimateteam.schema_migrations WHERE version >= 213;
                """);
        });
        string Value(string path) => rt.Game.InUnit(work => work.ScalarAsync<string>(
            "SELECT value::text FROM ultimateteam.content_rules WHERE file='market' AND path=@path::jsonb", ("path", path)));

        await using var source = NpgsqlDataSource.Create(rt.ConnectionString);
        await RelationalSchemaBootstrap.InstallForRuntimeAsync(source);
        Assert.Equal(0, rt.Game.InUnit(work => work.ScalarAsync<long>(
            "SELECT count(*) FROM ultimateteam.content_rules WHERE file='market' AND path->>1='durationsSeconds'")));
        Assert.Equal("200000", Value("""["aiListings","maxTarget"]"""));
        Assert.Equal("300", Value("""["aiListings","maxPerTopUp"]"""));
        Assert.Equal("200000", Value("""["aiListings","target"]"""));
        Assert.True(rt.Game.InUnit(work => work.ScalarAsync<bool>("SELECT to_regclass('ultimateteam.market_listings_active_league') IS NOT NULL")));

        // Start-up adds the new keys from the bundled file, and the rules load (an unknown key would fail them).
        var market = rt.Game.InUnit(async work =>
        {
            await RuleRows.FillAsync(work, GameRules.ReadFiles(rt.Game.Paths.DataRoot), NullLogger.Instance);
            return RulesJson.Deserialize<MarketRules>((await RuleRows.DocumentsAsync(work))["market"], "market rules in the test database");
        });
        Assert.Equal(6, market.AiListings.Durations.Count);
        Assert.Equal(rt.Game.Rules.Market.Listings.SearchTotalLimit, market.Listings.SearchTotalLimit);

        // An AI market that is switched off stays off.
        rt.Game.InUnit(work => work.ExecuteAsync("""
            SELECT set_config('ultimateteam.content_publish','on',true);
            UPDATE ultimateteam.content_rules SET value='0'::jsonb WHERE file='market' AND path='["aiListings","target"]'::jsonb;
            DELETE FROM ultimateteam.schema_migrations WHERE version >= 213;
            """));
        await RelationalSchemaBootstrap.InstallForRuntimeAsync(source);
        Assert.Equal("0", Value("""["aiListings","target"]"""));
    }

    private static long InsertAi(TestRuntime rt, long endTime, int index)
    {
        var resourceId = rt.Game.Players.Ids.Skip(index).First();
        var item = rt.Fut.Items.BuildPlayer(resourceId, 800_000_000_000 + index, "market");
        return rt.Game.Store().InsertMarketListing(MarketListingKind.Ai, "Scale test", null, resourceId, item,
            item["rating"]!.GetValue<long>(), 150, 1_000, Now - 3_600, endTime);
    }
}
