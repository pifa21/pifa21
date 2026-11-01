using System.Text.Json.Nodes;
using Aurora21.UltimateTeam.Core.Data.Repositories;
using Aurora21.UltimateTeam.Core.Helpers.Json;
using Aurora21.UltimateTeam.Core.Services.Store;
using Aurora21.UltimateTeam.Core.Web;
using Xunit;

namespace Aurora21.UltimateTeam.Tests.Api;

/// <summary>
/// Migration 191's Store packs, through the real catalogue, Store and pack-opening routes: one pack per top-five league and
/// Rest of World (24 Rare Gold players since migration 192, each from a club of that league), and the Flashback Pack (a Player
/// Pick of 5 Flashback cards since migration 192).
/// </summary>
public sealed class AntiRevivalLeaguePacksTests
{
    private const string G = "/ut/game/fifa21";

    private static long PackId(TestRuntime rt, string name) =>
        rt.Game.InUnit(uow => uow.QueryAsync("SELECT pack_id FROM ultimateteam.store_packs WHERE name=@name", r => r.GetInt64(0), ("name", name))).Single();

    private static List<long> Tiles(TestRuntime rt) =>
        rt.CallObject("GET", $"{G}/store/purchasegroup/all")["purchase"].Objects().Select(tile => tile["id"].L()).ToList();

    private static readonly long[] TopFive = [13, 53, 31, 19, 16];

    public static TheoryData<string, long> Leagues => new()
    {
        { "Premier League Pack", 13 }, { "LaLiga Pack", 53 }, { "Serie A Pack", 31 }, { "Bundesliga Pack", 19 }, { "Ligue 1 Pack", 16 },
        { "Rest of World Pack", 0 },
    };

    [Theory]
    [MemberData(nameof(Leagues))]
    public void ALeaguePackIsListedAndOpensToTenRareGoldPlayersOfThatLeague(string name, long league)
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        var pack = PackId(rt, name);
        Assert.DoesNotContain(pack, Tiles(rt));   // off the Store since migration 199; a copy a club owns still opens
        var config = rt.Game.Packs.GetPackConfig(pack);
        Assert.Equal((24L, 50000L, "special"), (config.Int("size"), config.Int("price"), config.Text("store_group")));
        var store = rt.Game.Store();
        var leagues = new HashSet<long>();
        for (var opening = 0; opening < 5; opening++)
        {
            store.DeletePile("unassigned");
            store.AddUnopenedPack(pack, "test");
            var response = rt.CallRaw("POST", $"{G}/purchased/items", new JsonObject { ["packId"] = pack });
            Assert.True(response.Status == 200, $"{name} returned {response.Status}: {response.Body}");
            var players = store.ListItems("unassigned").Where(item => item.Text("itemType", "player") == "player").ToList();
            Assert.Equal(24, players.Count);
            foreach (var player in players)
            {
                var card = rt.Game.Players.Find(player.Int("resourceId"))!;
                Assert.True(card.Rating >= 75, $"{name} drew a {card.Rating} card");
                var cardLeague = card.Int("leagueId");
                leagues.Add(cardLeague);
                if (league != 0) Assert.Equal(league, cardLeague);
                else Assert.True(!TopFive.Contains(cardLeague) && cardLeague != 2118, $"Rest of World drew a card of league {cardLeague}");
            }
        }
        if (league == 0) Assert.True(leagues.Count > 1, "Rest of World drew from one league only");
    }

    [Fact]
    public void TheFlashbackPoolIsTheCataloguesFlashbackCards()
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        var pool = rt.Fut.Pools.FlashbackCards();
        Assert.True(pool.Count >= 20, $"only {pool.Count} Flashback cards");
        // FIFA 21's Flashback card types (Flashback 37; the Libertadores Flashback Tévez the catalogue files with them), and
        // never a grant-only card.
        var typed = rt.Game.InUnit(uow => uow.QueryAsync("""
            SELECT d.native_resource_id FROM ultimateteam.item_definitions d
            JOIN ultimateteam.player_card_definitions p ON p.definition_id = d.definition_id
            JOIN ultimateteam.card_types t ON t.card_type_id = p.card_type_id
            WHERE t.name LIKE '%Flashback'
            """, r => r.GetInt64(0))).ToHashSet();
        Assert.All(pool, id => Assert.Contains(id, typed));
        Assert.All(pool, id => Assert.False(rt.Game.Cards.IsGrantOnly(id)));
    }

    [Fact]
    public void AFlashbackPackIsAPlayerPickOfFiveDifferentFlashbacks()
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        var pack = PackId(rt, "Flashback Pack");
        Assert.Contains(pack, Tiles(rt));
        var pool = rt.Fut.Pools.FlashbackCards();
        var store = rt.Game.Store();
        var offered = new HashSet<long>();
        for (var opening = 0; opening < 10; opening++)
        {
            store.DeletePile("unassigned");
            store.AddUnopenedPack(pack, "test");
            var response = rt.CallRaw("POST", $"{G}/purchased/items", new JsonObject { ["packId"] = pack });
            Assert.True(response.Status == 200, $"Flashback Pack returned {response.Status}: {response.Body}");
            // One pick token; its five choices are different Flashback footballers.
            var token = Assert.Single(store.ListItems("unassigned"));
            var choiceData = rt.CallObject("POST", $"{G}/item/nontargeted?itemId={token.Int("id")}")["choiceData"]!.AsArray().OfType<JsonObject>().ToList();
            var choices = choiceData.Select(item => item.Int("resourceId")).ToList();
            Assert.Equal(5, choices.Count);
            Assert.All(choices, id => Assert.Contains(id, pool));
            Assert.Equal(5, choices.Select(id => rt.Game.Players.Find(id)!.IntOr("assetId", id, id)).Distinct().Count());
            offered.UnionWith(choices);
            // Choosing keeps that Flashback.
            rt.Call("POST", $"{G}/playerpicks/item/{choices[0]}/select");
            Assert.Contains(store.ListItems("unassigned").Concat(store.ListItems("club")), item => item.Int("resourceId") == choices[0]);
        }
        Assert.True(offered.Count > 10, $"10 picks offered only {offered.Count} different Flashbacks");
    }

    [Fact]
    public void TheProCardPackIsNeverSold()
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        var pack = PackId(rt, "Pro Card Pack");
        Assert.DoesNotContain(pack, Tiles(rt));
        var bought = rt.CallRaw("POST", $"{G}/purchased/items", new JsonObject { ["packId"] = pack });
        Assert.NotEqual(200, bought.Status);
        Assert.Empty(rt.Game.Store().ListItems("unassigned"));
    }
}
