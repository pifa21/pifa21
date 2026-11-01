using System.Text.Json.Nodes;
using Aurora21.UltimateTeam.Core.Data.Repositories;
using Aurora21.UltimateTeam.Core.Helpers.Json;
using Aurora21.UltimateTeam.Core.Web;
using Xunit;

namespace Aurora21.UltimateTeam.Tests.Api;

/// <summary>
/// Migration 192 (owner, 2026-10-17): FUT Champions can be played any time without qualifying, and the 81+ Promo Player
/// Pick, through the real routes.
/// </summary>
public sealed class AntiRevivalChampionsAndPicksTests
{
    private const string G = "/ut/game/fifa21";

    /// <summary>Tuesday 2026-10-13 12:00 UTC, Thursday 2026-10-15 23:00 UTC and Friday 2026-10-16 06:59 UTC: outside retail's Friday-Monday window.</summary>
    public static TheoryData<long> MidWeek => new() { 1_792_324_800, 1_792_537_200, 1_792_565_940 };

    private static void PlayWeekendLeagueMatch(TestRuntime rt, long matchId)
    {
        rt.Call("POST", $"{G}/match", new JsonObject { ["squadId"] = 1, ["type"] = "ONLINE", ["championId"] = 1 });
        rt.PlayedRealSeconds();
        rt.CallObject("POST", $"{G}/match/end", new JsonObject
        {
            ["endReason"] = "WIN", ["matchId"] = matchId, ["matchStatusFlags"] = 0, ["secondsPlayed"] = 5461,
            ["myMatchStats"] = new JsonObject { ["goals"] = 2, ["penaltyGoals"] = 0 },
            ["opponentMatchStats"] = new JsonObject { ["goals"] = 0, ["penaltyGoals"] = 0 },
        });
    }

    [Theory]
    [MemberData(nameof(MidWeek))]
    public void FutChampionsIsLiveAnyDayAndCountsMatchesWithoutQualifying(long now)
    {
        using var rt = TestRuntime.Create(time: new TestRuntime.FixedTime(now));
        var rules = rt.Game.Rules.Seasons.WeekendLeague;
        Assert.True(rules.AlwaysOpen);
        Assert.Equal(604_800, rules.LengthSeconds);
        var live = rules.Live(now);
        Assert.NotNull(live);
        // An unplaced club with no FUT Champions Points is entered and its match counts.
        Assert.Null(rt.Game.InUnit(uow => uow.RivalsRecordAsync()));
        Assert.Contains(live!.Value.Id, rt.Game.InUnit(uow => rt.Fut.WeekendLeague.QualifiedIdsAsync(uow)));
        PlayWeekendLeagueMatch(rt, 901);
        var stats = rt.CallObject("GET", $"{G}/champion/user/stats");
        Assert.Equal((live.Value.Id, 1L), (stats.Int("championEventId"), stats.Int("gamesPlayed")));
    }

    [Fact]
    public void EveryMomentOfAWeekIsInsideAWeekendLeague()
    {
        using var rt = TestRuntime.Create();
        var rules = rt.Game.Rules.Seasons.WeekendLeague;
        for (var now = 1_792_000_000L; now < 1_792_000_000L + 3 * 604_800; now += 3_600)
            Assert.NotNull(rules.Live(now));
    }

    [Fact]
    public void TheEightyOnePromoPackHoldsTwentyFourCardsRated81PlusIncludingPromos()
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        // Migration 209 (owner, 2026-10-31): the 81+ Promo Player Pick is a regular pack of 24 players.
        var pack = rt.Game.InUnit(uow => uow.QueryAsync("SELECT pack_id FROM ultimateteam.store_packs WHERE name='81+ Promo Pack'", r => r.GetInt64(0))).Single();
        var config = rt.Game.Packs.GetPackConfig(pack);
        // 200 FIFA Points since migration 192, a quarter of that since 201 (owner: packs were too expensive in points).
        Assert.Equal((15000L, 50L, 0L, 24L), (config.Int("price"), config.Int("store_points_price"), config.Int("player_pick_count"), config.Int("size")));
        Assert.Equal(81, config.Int("min_rating"));
        Assert.NotEmpty(config.Arr("promo_codes")!);
        Assert.Contains(pack, rt.CallObject("GET", $"{G}/store/purchasegroup/all")["purchase"].Objects().Select(tile => tile.Int("id")));
        var store = rt.Game.Store();
        var specials = 0;
        var cards = 0;
        for (var opening = 0; opening < 4; opening++)
        {
            store.DeletePile("unassigned");
            store.AddUnopenedPack(pack, "test");
            var response = rt.CallRaw("POST", $"{G}/purchased/items", new JsonObject { ["packId"] = pack });
            Assert.True(response.Status == 200, $"81+ Promo Pack returned {response.Status}: {response.Body}");
            var items = store.ListItems("unassigned");
            Assert.Equal(24, items.Count);
            foreach (var item in items)
            {
                var card = rt.Game.Players.Find(item.Int("resourceId"))!;
                Assert.True(card.Rating >= 81, $"held a {card.Rating}");
                cards++;
                if (card.Rareflag > 1 || card.Special) specials++;
            }
        }
        Assert.True(specials > 0, $"{cards} cards held no promo card");
        Assert.True(specials < cards, "every card was a promo card");
    }

    [Fact]
    public void ANewClubStartsWithFiftyThousandFifaPoints()
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        Assert.Equal(50_000, rt.Game.Rules.Club.StartingFifaPoints);
        Assert.Equal(50_000, rt.Game.InUnit(uow => uow.FifaPointsAsync()));
    }

    [Fact]
    public void EveryCoinStorePackCanBeBoughtWithCoinsOrPoints()
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        var tiles = rt.CallObject("GET", $"{G}/store/purchasegroup/all")["purchase"].Objects().ToList();
        Assert.NotEmpty(tiles);
        foreach (var tile in tiles.Where(tile => tile.Int("coins") > 0))
        {
            var currencies = tile.Arr("currencies")!.OfType<JsonObject>().ToDictionary(c => c.Text("name"), c => c.Int("funds"));
            Assert.True(currencies.ContainsKey("coins") && currencies.ContainsKey("points"), $"{tile.Text("name")}: {string.Join(",", currencies.Keys)}");
            // 75 coins per point, rounded up to 10.
            // Migration 192: 75 coins a point; migration 201: a quarter of that price.
            var price192 = Math.Max(10, (long)Math.Ceiling(currencies["coins"] / 750.0) * 10);
            Assert.Equal(Math.Max(10, (long)Math.Ceiling(price192 / 40.0) * 10), currencies["points"]);
        }

        var pack = rt.Game.InUnit(uow => uow.QueryAsync("SELECT pack_id FROM ultimateteam.store_packs WHERE name='kevin Pack'", r => r.GetInt64(0))).Single();
        var config = rt.Game.Packs.GetPackConfig(pack);
        var store = rt.Game.Store();
        // With points: the points price is paid, coins are untouched.
        store.DeletePile("unassigned");
        var coins = store.Credits();
        var points = rt.Game.InUnit(uow => uow.FifaPointsAsync());
        var bought = rt.CallObject("POST", $"{G}/purchased/items", new JsonObject { ["packId"] = pack, ["currency"] = "POINTS" });
        Assert.Equal("PURCHASECOMPLETE", bought["state"].S());
        Assert.Equal((coins, points - config.Int("store_points_price")), (store.Credits(), rt.Game.InUnit(uow => uow.FifaPointsAsync())));
        Assert.Equal(24, store.ListItems("unassigned").Count(item => item.Text("itemType") == "player"));
        // With coins: the coin price is paid, points are untouched.
        store.DeletePile("unassigned");
        store.AddCredits(Math.Max(0, config.Int("price") - store.Credits()));
        coins = store.Credits();
        points = rt.Game.InUnit(uow => uow.FifaPointsAsync());
        bought = rt.CallObject("POST", $"{G}/purchased/items", new JsonObject { ["packId"] = pack, ["currency"] = "COINS" });
        Assert.Equal("PURCHASECOMPLETE", bought["state"].S());
        Assert.Equal((coins - config.Int("price"), points), (store.Credits(), rt.Game.InUnit(uow => uow.FifaPointsAsync())));
    }
}
