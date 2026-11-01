using System.Text.Json.Nodes;
using Npgsql;
using Aurora21.UltimateTeam.Core.Data;
using Aurora21.UltimateTeam.Core.Data.Repositories;
using Aurora21.UltimateTeam.Core.Helpers.Json;
using Aurora21.UltimateTeam.Core.Services.Market;
using Xunit;

namespace Aurora21.UltimateTeam.Tests.Api;

/// <summary>
/// AI buyers (rules/market.json aiBuyers, 2026-10-29, off by default): they buy players' listings priced near the card's value at
/// Buy Now, paying the seller from no club, within a server-wide and a per-club daily coin cap.
/// </summary>
public sealed class AiBuyerTests
{
    private const string G = "/ut/game/fifa21";
    private const long Now = 1_792_400_000;

    [Fact]
    public void AiBuyersAreOffByDefaultAndBuyMoreReadilyTheCheaperAListingIs()
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        var buyers = rt.Game.Rules.Market.AiBuyers;
        Assert.Equal(0, buyers.DailyCoinCap);
        Assert.False(buyers.Enabled);
        Assert.Equal(0, buyers.ChanceFor(buyers.MaxPriceFactor + 0.01, 30));
        Assert.Equal(buyers.ChanceFor(buyers.FullChanceFactor, 3600), buyers.ChanceFor(buyers.FullChanceFactor / 2, 3600));
        Assert.Equal(buyers.BuyChancePerHour, buyers.ChanceFor(buyers.FullChanceFactor, 3600), 9);
        var midway = (buyers.FullChanceFactor + buyers.MaxPriceFactor) / 2;
        Assert.Equal(buyers.BuyChancePerHour / 2, buyers.ChanceFor(midway, 3600), 9);
        Assert.True(buyers.ChanceFor(buyers.FullChanceFactor, 30) < buyers.ChanceFor(buyers.FullChanceFactor, 3600));
    }

    /// <summary>
    /// A listing priced under value sells once it has been up minListedSeconds: its seller gets the price less tax from no club, the
    /// card is gone, a player's bid on it is refunded, and the trade is logged with no buyer. An overpriced listing and a fresh one
    /// stay on the market.
    /// </summary>
    [Fact]
    public async Task AnAiBuyerPaysTheSellerFromNoClubAndRefundsAPlayersBid()
    {
        var clock = new TestRuntime.MovableTime(Now);
        var connection = Database(dailyCap: 10_000_000, clubCap: 10_000_000);
        using var seller = Club(connection, 910001, clock);
        using var bidder = Club(connection, 910002, clock);
        try
        {
            var market = seller.Game.Rules.Market;
            var (resource, value) = GoldCard(seller);
            var cheap = List(seller, resource, market.SnapDown(value * 4 / 5));
            var dear = List(seller, resource, market.SnapUp(value * 13 / 10));
            clock.Now += market.AiBuyers.MinListedSeconds;
            var fresh = List(seller, resource, market.SnapDown(value * 4 / 5));

            var listing = await Listing(seller, cheap);
            var bidderCoins = await Credits(bidder);
            await bidder.Fut.Market.PlaceBidAsync(cheap, listing.StartingBid);
            var sellerCoins = await Credits(seller);

            var run = await new MarketMaintenanceJob(seller.Fut).RunOnceAsync();
            Assert.Equal(1, run.AiBuys);
            var sold = await Listing(seller, cheap);
            Assert.Equal((MarketState.Closed, (long?)null, listing.BuyNow), (sold.State, sold.BidderClubId, sold.SoldPrice));
            Assert.Equal(sellerCoins + market.SellerProceeds(listing.BuyNow), await Credits(seller));
            Assert.Equal(bidderCoins, await Credits(bidder));
            Assert.Null(await seller.Game.ReadAsync(work => work.GetItemAsync(listing.SellerItemId!.Value), CancellationToken.None));
            var trade = (await seller.Game.ReadAsync(work => work.QueryAsync(
                "SELECT buyer_club_id IS NULL, price, seller_proceeds FROM ultimateteam.market_trades WHERE trade_id = @trade",
                row => (NoBuyer: row.GetBoolean(0), Price: row.GetInt64(1), Proceeds: row.GetInt64(2)), ("trade", cheap)), CancellationToken.None)).Single();
            Assert.Equal((true, listing.BuyNow, market.SellerProceeds(listing.BuyNow)), trade);
            Assert.Equal(MarketState.Active, (await Listing(seller, dear)).State);
            Assert.Equal(MarketState.Active, (await Listing(seller, fresh)).State);
        }
        finally
        {
            bidder.Detach();
        }
    }

    /// <summary>One club receives at most clubDailyCoinCap a UTC day, and the server pays at most dailyCoinCap; a new day starts over.</summary>
    [Fact]
    public async Task AiBuyersStopAtTheClubAndServerDailyCaps()
    {
        var clock = new TestRuntime.MovableTime(Now);
        long resource, price, proceeds;
        using (var probe = TestRuntime.Create(marketTarget: 0))
        {
            var market = probe.Game.Rules.Market;
            (resource, var value) = GoldCard(probe);
            price = market.SnapDown(value * 4 / 5);
            proceeds = market.SellerProceeds(price);
        }
        // A club may receive one sale's proceeds a day, and the server pays two sales in all.
        var connection = Database(dailyCap: 2 * proceeds, clubCap: proceeds);
        using var seller = Club(connection, 910001, clock);
        using var other = Club(connection, 910002, clock);
        try
        {
            var mine = new[] { List(seller, resource, price), List(seller, resource, price) };
            var theirs = new[] { List(other, resource, price), List(other, resource, price) };
            clock.Now += seller.Game.Rules.Market.AiBuyers.MinListedSeconds;

            var job = new MarketMaintenanceJob(seller.Fut);
            Assert.Equal(2, (await job.RunOnceAsync()).AiBuys);
            Assert.Equal(0, (await job.RunOnceAsync()).AiBuys);
            Assert.Equal((1, 1), (await Sold(seller, mine), await Sold(other, theirs)));

            // The next UTC day, each club's other listing sells.
            clock.Now = Now - Now % 86400 + 86400 + 60;
            Assert.Equal(2, (await job.RunOnceAsync()).AiBuys);
            Assert.Equal((2, 2), (await Sold(seller, mine), await Sold(other, theirs)));
        }
        finally
        {
            other.Detach();
        }
    }

    private static async Task<int> Sold(TestRuntime rt, long[] trades) =>
        (await Task.WhenAll(trades.Select(trade => Listing(rt, trade)))).Count(listing => listing.State == MarketState.Closed);

    private static string Database(long dailyCap, long clubCap)
    {
        var connection = PostgresTestCluster.CreateInstalledDatabase();
        using (var source = NpgsqlDataSource.Create(connection))
        {
            RelationalSchemaBootstrap.InstallFreshAsync(source).GetAwaiter().GetResult();
        }
        // Start-up fills the rules from the bundled files; set the AI buyers once they are there.
        using (var rt = Club(connection, 910000, new TestRuntime.FixedTime(Now)))
        {
            rt.Detach();
        }
        SetCaps(connection, dailyCap, clubCap);
        return connection;
    }

    private static void SetCaps(string connection, long dailyCap, long clubCap)
    {
        using var source = NpgsqlDataSource.Create(connection);
        using var command = source.CreateCommand("""
            SELECT set_config('ultimateteam.content_publish', 'on', false);
            UPDATE ultimateteam.content_rules SET value = to_jsonb(CASE path->>1
                WHEN 'dailyCoinCap' THEN @daily WHEN 'clubDailyCoinCap' THEN @club WHEN 'buyChancePerHour' THEN 1 END)
            WHERE file = 'market' AND path->>0 = 'aiBuyers' AND path->>1 IN ('dailyCoinCap', 'clubDailyCoinCap', 'buyChancePerHour');
            """);
        command.Parameters.AddWithValue("daily", dailyCap);
        command.Parameters.AddWithValue("club", clubCap);
        command.ExecuteNonQuery();
    }

    private static TestRuntime Club(string connection, long persona, TimeProvider time) =>
        TestRuntime.Create(connectionString: connection, relationalSlice: true, time: time, marketTarget: 0,
            prepareRoot: root =>
            {
                Directory.CreateDirectory(Path.Combine(root, "user-config"));
                File.WriteAllText(Path.Combine(root, "user-config", "config.json"), new JsonObject
                {
                    ["persona_id"] = persona, ["nucleus_id"] = persona + 100000, ["display_name"] = "Buyer test " + persona,
                }.ToJsonString());
            });

    /// <summary>A tradeable base gold card worth at least 5,000 coins, and its value.</summary>
    private static (long Resource, long Value) GoldCard(TestRuntime rt)
    {
        var market = rt.Game.Rules.Market;
        return rt.Game.Players.Entries
            .Where(entry => entry.Value.Rating >= 80 && !entry.Value.IsSpecial && entry.Key <= 0x00FFFFFF && !entry.Value.Bool("untradeable"))
            .Select(entry => (entry.Key, market.FairValueFor(entry.Key, entry.Value.Rating, entry.Value.Rareflag, entry.Value.IsSpecial)))
            .First(card => card.Item2 >= 5_000 && rt.Game.Cards.MarketPriceBounds(card.Key).Maximum >= card.Item2 * 2);
    }

    /// <summary>Lists a fresh copy of the card for 3 days at a Buy Now of <paramref name="buyNow"/>, starting at half of it.</summary>
    private static long List(TestRuntime rt, long resource, long buyNow)
    {
        var id = rt.Game.RunAsync("ai-buyer-test-player", async work =>
        {
            var item = rt.Fut.Items.BuildPlayer(resource, await work.NextItemIdAsync(), "club");
            item["untradeable"] = false;
            await work.SaveItemAsync(item);
            return item.IntKeep("id");
        }, CancellationToken.None).GetAwaiter().GetResult();
        var market = rt.Game.Rules.Market;
        return rt.CallObject("POST", G + "/auctionhouse", new JsonObject
        {
            ["itemId"] = id, ["startingBid"] = market.SnapDown(buyNow / 2), ["buyNowPrice"] = buyNow, ["duration"] = 3 * 86400,
        }).IntKeep("tradeId");
    }

    private static Task<MarketListing> Listing(TestRuntime rt, long trade) =>
        rt.Game.ReadAsync(async work => (await work.MarketListingAsync(trade))!, CancellationToken.None);

    private static Task<long> Credits(TestRuntime rt) => rt.Game.ReadAsync(work => work.CreditsAsync(), CancellationToken.None);
}
