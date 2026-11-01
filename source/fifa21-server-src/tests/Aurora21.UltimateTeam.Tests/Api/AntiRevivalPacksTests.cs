using System.Text.Json.Nodes;
using Aurora21.UltimateTeam.Core.Data.Repositories;
using Aurora21.UltimateTeam.Core.Helpers.Json;
using Xunit;

namespace Aurora21.UltimateTeam.Tests.Api;

/// <summary>
/// Migration 181's account packs, through the real Store and pack-opening routes: listed in the Promo section, bought for
/// coins, opened, and every card drawn from FIFA 21's own catalogue within the pack's clubs or nations.
/// </summary>
public sealed class AntiRevivalPacksTests
{
    private const string G = "/ut/game/fifa21";

    public static TheoryData<string, long[], long[]> Packs => new()
    {
        { "kxyn Pack", [], [52, 53, 54, 55, 56, 57, 58, 59, 60, 61] },
        { "Rageed Pack", [11, 237, 114153, 243], [] },
        { "kevin Pack", [5, 241, 9], [] },
    };

    [Theory]
    [MemberData(nameof(Packs))]
    public void ThePackIsSoldInThePromoSectionAndOpensWithItsOwnPlayers(string name, long[] teams, long[] nations)
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        var store = rt.Game.Store();
        var packId = rt.Game.InUnit(uow => uow.QueryAsync("SELECT pack_id FROM ultimateteam.store_packs WHERE name=@name",
            reader => reader.GetInt64(0), ("name", name))).Single();
        var config = rt.Game.Packs.GetPackConfig(packId);
        Assert.Equal("special", config.Text("store_group"));

        // Visible in the coin Store.
        var tiles = rt.CallObject("GET", $"{G}/store/purchasegroup/all")["purchase"].Objects().ToList();
        Assert.Contains(tiles, tile => tile["id"].L() == packId);

        // Bought with coins and opened through the real route.
        store.DeletePile("unassigned");
        store.AddCredits(60_000 - store.Credits());
        var bought = rt.CallObject("POST", $"{G}/purchased/items", new JsonObject { ["packId"] = packId });
        Assert.Equal("PURCHASECOMPLETE", bought["state"].S());
        Assert.Equal(10_000, store.Credits());
        AssertCards(rt, store.ListItems("unassigned"), teams, nations);

        // Twenty more openings of the same pack: every card stays inside the pack's clubs or nations.
        for (var opening = 0; opening < 20; opening++)
        {
            store.DeletePile("unassigned");
            store.AddUnopenedPack(packId, "test");
            var response = rt.CallRaw("POST", $"{G}/purchased/items", new JsonObject { ["packId"] = packId });
            Assert.True(response.Status == 200, $"{name} returned {response.Status}: {response.Body}");
            AssertCards(rt, store.ListItems("unassigned"), teams, nations);
        }
    }

    private static void AssertCards(TestRuntime rt, List<JsonObject> items, long[] teams, long[] nations)
    {
        var players = items.Where(item => item.Text("itemType") == "player").ToList();
        Assert.Equal(24, players.Count);   // migration 192
        foreach (var item in players)
        {
            var card = rt.Game.Players.Find(item.Int("resourceId"));
            Assert.NotNull(card); // a real catalogue card, never an invented id
            Assert.True(card!.Rating >= 75, $"{card.Text("name")} is rated {card.Rating}");
            Assert.True(card.Rareflag >= 1, $"{card.Text("name")} is not rare");
            if (teams.Length > 0) Assert.Contains(card.Int("teamid"), teams);
            if (nations.Length > 0) Assert.Contains(card.Int("nation"), nations);
        }
        Assert.Equal(players.Count, players.Select(item => rt.Game.Players.Find(item.Int("resourceId"))!.IntOr("assetId", 0, 0)).Distinct().Count());
    }
}
