using System.Text.Json.Nodes;
using Aurora21.UltimateTeam.Core.Data;
using Aurora21.UltimateTeam.Core.Helpers.Json;
using Aurora21.UltimateTeam.Core.Services.Market;
using Xunit;

namespace Aurora21.UltimateTeam.Tests.Api;

/// <summary>
/// AI bidders (rules/market.json aiBidders, 2026-10-29): rival bids on AI listings in their last minutes. They outbid players (who get
/// their coins back and FIFA's outbid state), answer each other up to the listing's ceiling, never reach its Buy Now, and leave no
/// coins behind when they win.
/// </summary>
public sealed class AiBidderTests
{
    private const long Now = 1_792_400_000;

    [Fact]
    public void AListingsBiddersAreFixedByItsTradeIdAndBidMoreOftenNearTheEnd()
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        var bidders = rt.Game.Rules.Market.AiBidders;
        Assert.True(bidders.Enabled);
        var ceilings = Enumerable.Range(1, 20_000).Select(id => bidders.CeilingFor(id)).ToList();
        Assert.Equal(ceilings[41], bidders.CeilingFor(42));
        Assert.InRange(ceilings.Count(ceiling => ceiling is not null) / (double)ceilings.Count, bidders.Share - 0.015, bidders.Share + 0.015);
        Assert.All(ceilings.OfType<double>(), ceiling => Assert.InRange(ceiling, bidders.CeilingFactor.Minimum, bidders.CeilingFactor.Maximum));

        Assert.Equal(0, bidders.ChanceAt(bidders.WindowSeconds + 1, aiLeads: false));
        Assert.True(bidders.ChanceAt(bidders.WindowSeconds / 2, false) < bidders.ChanceAt(10, false));
        Assert.Equal(bidders.PeakChance, bidders.ChanceAt(0, false));
        Assert.Equal(bidders.PeakChance * bidders.RivalChance, bidders.ChanceAt(0, true), 9);
    }

    /// <summary>
    /// With every AI listing drawing bidders that bid every pass: the AI outbids the player and refunds them, the player sees
    /// outbid, then the AI bidders answer each other until the listing's ceiling and it ends unsold to any club. A listing that
    /// starts above its ceiling draws no bid. Unwatched, the finished listing is purged like an unbid one.
    /// </summary>
    [Fact]
    public async Task AiBiddersOutbidAPlayerThenEachOtherUpToTheCeilingAndLeaveNoCoins()
    {
        var clock = new TestRuntime.MovableTime(Now);
        using var first = TestRuntime.Create(time: clock, marketTarget: 0);
        first.Game.InUnit(work => work.ExecuteAsync("""
            UPDATE ultimateteam.content_rules SET value = CASE path::text
                WHEN '["aiBidders", "share"]' THEN '1' WHEN '["aiBidders", "peakChance"]' THEN '1'
                WHEN '["aiBidders", "rivalChance"]' THEN '1' WHEN '["aiBidders", "windowSeconds"]' THEN '1000000000' END::jsonb
            WHERE file = 'market' AND path::text IN ('["aiBidders", "share"]', '["aiBidders", "peakChance"]', '["aiBidders", "rivalChance"]', '["aiBidders", "windowSeconds"]')
            """));
        using var rt = TestRuntime.Create(connectionString: first.Detach(), time: clock, marketTarget: 0);
        var market = rt.Game.Rules.Market;
        // A window of a billion seconds: each pass bids with a chance all but 1.
        Assert.Equal(1, market.AiBidders.Share);
        var store = rt.Game.Store();
        store.AddCredits(1_000_000);

        var (resourceId, value) = rt.Game.Players.Entries
            .Where(entry => entry.Value.Rating >= 80 && !entry.Value.IsSpecial && entry.Key <= 0x00FFFFFF)
            .Select(entry => (entry.Key, Value: market.FairValueFor(entry.Key, entry.Value.Rating, entry.Value.Rareflag, entry.Value.IsSpecial)))
            .First(card => card.Value >= 5_000);
        long Insert(long starting, long buyNow, int index)
        {
            var item = rt.Fut.Items.BuildPlayer(resourceId, 800_000_000_000 + index, "market");
            return store.InsertMarketListing(MarketListingKind.Ai, "Bid war test", null, resourceId, item, item["rating"]!.GetValue<long>(),
                starting, buyNow, Now - 3_600, Now + 5);
        }
        var contested = Insert(market.SnapUp(value / 2), market.SnapUp(value * 3), 0);
        var tooDear = Insert(market.SnapUp((long)(value * market.AiBidders.CeilingFactor.Maximum) + 1_000), market.SnapUp(value * 3), 1);
        var ceiling = value * market.AiBidders.CeilingFor(contested)!.Value;

        var starting = store.MarketListing(contested)!.StartingBid;
        var credits = store.Credits();
        rt.Fut.Market.PlaceBid(contested, starting);
        Assert.Equal(credits - starting, store.Credits());

        var job = new MarketMaintenanceJob(rt.Fut);
        Assert.Equal(1, (await job.RunOnceAsync()).AiBids);
        var outbid = store.MarketListing(contested)!;
        Assert.Equal((starting + market.BidIncrement(starting), (long?)null), (outbid.CurrentBid, outbid.BidderClubId));
        Assert.Equal(Now + market.Listings.BidExtensionSeconds + market.MaintenanceIntervalSeconds, outbid.EndTime);
        Assert.Equal(credits, store.Credits());
        var watchlist = rt.Fut.Market.Watchlist();
        Assert.Equal(1, watchlist.Int("outbid"));
        Assert.Equal("outbid", watchlist["auctionInfo"]!.AsArray().OfType<JsonObject>().Single(trade => trade.Int("tradeId") == contested).Str("bidState"));
        Assert.Equal(0, store.MarketListing(tooDear)!.CurrentBid);

        // The AI bidders answer each other each pass, each bid leaving time for the next pass, until the ceiling.
        for (var pass = 0; pass < 500 && store.MarketListing(contested)!.State == MarketState.Active; pass++)
        {
            clock.Now += market.MaintenanceIntervalSeconds + 1;
            await job.RunOnceAsync();
        }
        var won = store.MarketListing(contested)!;
        Assert.Equal((MarketState.Expired, (long?)null), (won.State, won.BidderClubId));
        Assert.InRange(won.CurrentBid, starting + 2 * market.BidIncrement(starting), (long)ceiling);
        Assert.True(won.CurrentBid + market.BidIncrement(won.CurrentBid) > ceiling);
        Assert.Equal(credits, store.Credits());
        Assert.Equal(0, store.MarketListing(tooDear)!.CurrentBid);

        // Watched (the player bid), it stays; unwatched, the purge takes it once it has been over a while.
        clock.Now = won.EndTime + market.AiListings.PurgeAfterSeconds;
        await job.RunOnceAsync();
        Assert.NotNull(store.MarketListing(contested));
        rt.Game.InUnit(work => work.ExecuteAsync("DELETE FROM ultimateteam.market_watch WHERE market_listing_id = @trade", ("trade", contested)));
        await job.RunOnceAsync();
        Assert.Null(store.MarketListing(contested));
    }

    /// <summary>A player who answers an AI bid pays only their own bid: no one is refunded, as the AI bid held no coins.</summary>
    [Fact]
    public async Task APlayerWhoOutbidsTheAiPaysOnlyTheirOwnBid()
    {
        var clock = new TestRuntime.MovableTime(Now);
        using var first = TestRuntime.Create(time: clock, marketTarget: 0);
        first.Game.InUnit(work => work.ExecuteAsync("""
            UPDATE ultimateteam.content_rules SET value = CASE path::text WHEN '["aiBidders", "windowSeconds"]' THEN '1000000000' ELSE '1' END::jsonb
            WHERE file = 'market' AND path::text IN ('["aiBidders", "share"]', '["aiBidders", "peakChance"]', '["aiBidders", "windowSeconds"]')
            """));
        using var rt = TestRuntime.Create(connectionString: first.Detach(), time: clock, marketTarget: 0);
        var market = rt.Game.Rules.Market;
        var store = rt.Game.Store();
        store.AddCredits(1_000_000);
        var resourceId = rt.Game.Players.Entries.First(entry => entry.Value.Rating >= 80 && !entry.Value.IsSpecial && entry.Key <= 0x00FFFFFF).Key;
        var meta = rt.Game.Players.Find(resourceId)!;
        var value = market.FairValueFor(resourceId, meta.Rating, meta.Rareflag, meta.IsSpecial);
        var item = rt.Fut.Items.BuildPlayer(resourceId, 800_000_000_000, "market");
        // A window of a billion seconds: the chance of a bid in a pass is all but 1.
        var trade = store.InsertMarketListing(MarketListingKind.Ai, "Bid war test", null, resourceId, item, item["rating"]!.GetValue<long>(),
            market.SnapUp(value / 4), market.SnapUp(value * 3), Now - 3_600, Now + 1);
        await new MarketMaintenanceJob(rt.Fut).RunOnceAsync();
        var led = store.MarketListing(trade)!;
        Assert.True(led.CurrentBid > 0 && led.BidderClubId is null);

        var credits = store.Credits();
        var answer = led.CurrentBid + market.BidIncrement(led.CurrentBid);
        rt.Fut.Market.PlaceBid(trade, answer);
        Assert.Equal(credits - answer, store.Credits());
        Assert.Equal((answer, (long?)rt.Game.ClubId), (store.MarketListing(trade)!.CurrentBid, store.MarketListing(trade)!.BidderClubId));
    }
}
