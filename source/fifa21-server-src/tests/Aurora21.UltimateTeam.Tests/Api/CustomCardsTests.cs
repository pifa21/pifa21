using System.Text.Json.Nodes;
using Aurora21.UltimateTeam.Core.Data.Repositories;
using Aurora21.UltimateTeam.Core.Helpers.Json;
using Aurora21.UltimateTeam.Core.Services.Store;
using Aurora21.UltimateTeam.Core.Web;
using Xunit;

namespace Aurora21.UltimateTeam.Tests.Api;

/// <summary>
/// Migration 195: the Anti Revival custom cards (images in D:\cards, database-setup/custom-cards), the Custom Cards player
/// pick and the custom card SBCs, through the real catalogue, Store and pack-opening routes. The SBCs themselves are solved
/// and submitted end to end in <see cref="AntiRevivalSbcTests"/>.
/// </summary>
public sealed class CustomCardsTests
{
    private const string G = "/ut/game/fifa21";

    private static JsonObject Source() =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(TestRuntime.DataRoot, "..", "..", "..", "database-setup",
            "custom-cards", "cards.json")))!.AsObject();

    private static JsonObject CustomPlayers() =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(TestRuntime.DataRoot, "custom-players.json")))!.AsObject();

    /// <summary>Each image's card by its file name: the resource id generated for it.</summary>
    private static Dictionary<string, long> ByImage() => CustomPlayers()
        .Where(entry => entry.Value!["customCardImage"] is not null)
        .ToDictionary(entry => entry.Value!["customCardImage"]!.GetValue<string>(), entry => long.Parse(entry.Key));

    /// <summary>Redeems the pick token a pack opened to and returns the cards it offers (the route FIFA 21 calls).</summary>
    private static List<long> Choices(TestRuntime rt)
    {
        var token = Assert.Single(rt.Game.Store().ListItems("unassigned"));
        return rt.CallObject("POST", $"{G}/item/nontargeted?itemId={token.Int("id")}")["choiceData"]!.AsArray().OfType<JsonObject>()
            .Select(choice => choice.Int("resourceId")).ToList();
    }

    [Fact]
    public void EveryImageIsACardWithItsRatingPositionAndFaceStatsThatMatchesUse()
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        var images = Source()["cards"]!.AsArray().OfType<JsonObject>().ToList();
        var ids = ByImage();
        Assert.Equal(60, images.Count);
        Assert.Equal(60, ids.Count);
        foreach (var image in images)
        {
            var id = ids[image["file"]!.GetValue<string>()];
            var card = rt.Game.Players.Find(id);
            Assert.NotNull(card);
            Assert.Equal(image["rating"]!.GetValue<int>(), card!.Rating);
            Assert.Equal(image["position"]!.GetValue<string>(), card.Position);
            Assert.Equal(image["face"]!.AsArray().Select(v => v!.GetValue<long>()), card.Get("face")!.AsArray().Select(v => v!.GetValue<long>()));
            Assert.True(card.Special);
            Assert.True(card.Bool("untradeable"));
            Assert.True(rt.Game.Cards.IsGrantOnly(id));
            // A complete attribute record that reproduces the face stats: matches use the card's own attributes.
            Assert.NotEqual(0, rt.Game.Cards.AttributeRecordVersion(id));
        }
        // The relational catalogue holds the same cards, with a real FIFA 21 card type of the card's rarity.
        var rows = rt.Game.InUnit(uow => uow.QueryAsync("""
            SELECT d.native_resource_id, p.rating, p.position, r.native_rareflag, p.default_untradeable
            FROM ultimateteam.item_definitions d JOIN ultimateteam.player_card_definitions p USING (definition_id)
            JOIN ultimateteam.card_types c ON c.card_type_id = p.card_type_id JOIN ultimateteam.native_rarities r ON r.native_rarity_id = c.native_rarity_id
            WHERE d.family_id = 1 AND d.native_resource_id = ANY(@ids)
            """, r => (r.GetInt64(0), r.GetInt32(1), r.GetString(2), r.GetInt64(3), r.GetBoolean(4)), ("ids", ids.Values.ToArray())));
        Assert.Equal(60, rows.Count);
        Assert.All(rows, row =>
        {
            var card = rt.Game.Players.Find(row.Item1)!;
            Assert.Equal((card.Rating, card.Position, card.Rareflag, true), ((long)row.Item2, row.Item3, row.Item4, row.Item5));
        });
    }

    [Fact]
    public void CardsRatedNinetySixOrMoreAreSbcRewardsAndTheRestAreThePick()
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        var custom = rt.Game.Rules.Cards.CustomCards;
        Assert.Equal(19, custom.Sbc.Count);
        Assert.Equal(41, custom.Pick.Count);
        Assert.All(custom.Sbc, id => Assert.True(rt.Game.Players.Find(id)!.Rating >= 96));
        Assert.All(custom.Pick, id => Assert.True(rt.Game.Players.Find(id)!.Rating < 96));
        foreach (var id in custom.Sbc)
        {
            var set = rt.Game.Sbc.Sets.Single(s => s.Key == $"AR_CUSTOM_{id}");
            Assert.Equal(rt.Game.Players.Find(id)!.Rating == 99, rt.Game.Sbc.IsLive(set.Key));   // 208: only 99s stay live
            Assert.False(set.Source.Bool("repeatable"));
            // Migration 196: the SBC pays the card itself, so FIFA shows it as the reward tile.
            var reward = set.Source.Obj("rewards")!.Arr("entries")!.OfType<JsonObject>().Single();
            Assert.Equal(("PLAYER", id), (reward.Text("type"), reward.Obj("attributes")!.Int("resourceId")));
            Assert.Equal([id], rt.Fut.Pools.Named($"custom_card_{id}")!);
            // The set tile is the owner's image of the card (sbc-art/AR_CUSTOM_<id>.png, served by the set's image id).
            Assert.True(File.Exists(Path.Combine(TestRuntime.DataRoot, "sbc-art", $"AR_CUSTOM_{id}.png")));
            // The card's portrait is the photo from that image (custom-playerheads/p<id>.dds), not EA's art for the id.
            Assert.True(File.Exists(Path.Combine(TestRuntime.DataRoot, "custom-playerheads", $"p{id}.dds")));
        }
        // A pool name that is not one of the SBC cards holds nothing.
        Assert.Empty(rt.Fut.Pools.Named($"custom_card_{custom.Pick.First()}")!);
        Assert.Empty(rt.Fut.Pools.Named("custom_card_x")!);
    }

    [Fact]
    public void BigWinsStreaksAndCleanSheetWinsCountAndPayCustomCards()
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        void Match(long mine, long theirs) => rt.Game.InUnit(uow => rt.Fut.Objectives.RecordMatchAsync(uow, mine, theirs, mine > theirs, draft: false));
        Match(6, 0);   // big wins, five goals, clean-sheet wins (3.0.28: the targets are 3 big wins and 5 in a row)
        Match(5, 0);
        Match(7, 1);
        Match(1, 0);
        Match(2, 0);   // five wins in a row
        Match(0, 1);   // the run ends; the best run stays
        Match(1, 0);
        var stats = rt.Game.InUnit(async uow => (await uow.ObjectivesAsync(rt.Game.Rules.Objectives)).Stats);
        Assert.Equal((3L, 5L, 3L, 5L), (stats["bigWins"], stats["winStreak"], stats["fiveGoalMatches"], stats["cleanSheetWins"]));

        var campaign = rt.CallObject("GET", $"{G}/scmp/campaign/active");
        var groups = campaign["categories"]![0]!["groups"].Objects().Select(group => group["groupId"].L()).ToList();
        Assert.Contains(40L, groups);
        Assert.Contains(41L, groups);                 // Elite Custom Challenges (3.0.28)
        Assert.Equal(10, rt.Game.Rules.Objectives.GrindGroups.Single(group => group.Id == 41).Objectives.Count);
        Assert.DoesNotContain(20L, groups);           // Stadium Development is free, not an objective
        rt.Game.Store().DeletePile("unassigned");
        rt.CallObject("POST", $"{G}/scmp/campaign/group/40/objective/4001/rewards");
        Assert.NotEmpty(rt.Game.Store().ItemsWithResource(251847482));   // Demolition Job: the 94 Coutinho custom card
        rt.CallObject("POST", $"{G}/scmp/campaign/group/40/objective/4002/rewards");
        Assert.NotEmpty(rt.Game.Store().ItemsWithResource(251874834));   // Hot Streak: the 93 Fekir custom card
    }

    [Fact]
    public void StadiumDevelopmentIsGrantedFreeOnceWhenTheCampaignLoads()
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        var free = rt.Game.Rules.Objectives.FreeGroups;
        Assert.Equal([20L, 21L, 22L], free);
        rt.CallObject("GET", $"{G}/scmp/campaign/active");
        var state = rt.Game.InUnit(async uow => await uow.ObjectivesAsync(rt.Game.Rules.Objectives));
        var stadiumGroups = rt.Game.Rules.Objectives.GrindGroups.Where(group => free.Contains(group.Id)).ToList();
        Assert.All(stadiumGroups, group => Assert.Contains(group.Id, state.ClaimedGroups));
        Assert.All(stadiumGroups.SelectMany(group => group.Objectives), objective => Assert.Contains(objective.Id, state.ClaimedObjectives));
        // Both upper FUT Stadium tiers are open.
        Assert.All(rt.Game.Rules.Club.Venues.FutStadiums, venue => Assert.True(rt.Game.InUnit(async uow => await rt.Fut.Vanity.VenueOpenAsync(uow, venue))));
        // Every My Stadium slot is open to edit (3.0.27), locked ones included.
        var unlocked = rt.Game.InUnit(async uow => await rt.Fut.Vanity.UnlockedSlotsAsync(uow));
        Assert.All(rt.Game.Rules.Club.MyStadiumSlots, slot => Assert.Contains(rt.Game.Rules.Club.SlotIdOf(slot), unlocked));
        // Loading again grants nothing twice.
        var items = rt.Game.Store().ListItems("unassigned").Count;
        rt.CallObject("GET", $"{G}/scmp/campaign/active");
        Assert.Equal(items, rt.Game.Store().ListItems("unassigned").Count);
    }

    [Fact]
    public void TheManagersPackIsInTheClubPacksTabAndOpensSeventyFiveDifferentManagers()
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        long Pack(string name) => rt.Game.InUnit(uow => uow.QueryAsync("SELECT pack_id FROM ultimateteam.store_packs WHERE name=@name", r => r.GetInt64(0), ("name", name))).Single();
        var tiles = rt.CallObject("GET", $"{G}/store/purchasegroup/all")["purchase"].Objects().Select(tile => tile["id"].L()).ToList();
        foreach (var name in new[] { "Managers Pack", "Consumables Pack", "Tifo Pack", "My Stadium Pack", "Club Identity Pack" })
        {
            var config = rt.Game.Packs.GetPackConfig(Pack(name));
            Assert.Contains(Pack(name), tiles);
            Assert.Equal("special", config.Text("store_group"));               // the Promo Packs tab: a name FIFA 21 has
            Assert.Equal("tokens", config.Text("store_section"));      // their own tab again (migration 197)
        }
        var managers = Pack("Managers Pack");
        var store = rt.Game.Store();
        store.DeletePile("unassigned");
        store.AddUnopenedPack(managers, "test");
        Assert.Equal(200, rt.CallRaw("POST", $"{G}/purchased/items", new JsonObject { ["packId"] = managers }).Status);
        var opened = store.ListItems("unassigned");
        Assert.Equal(75, opened.Count);
        Assert.All(opened, item => Assert.Equal("manager", item.Text("itemType")));
        Assert.Equal(75, opened.Select(item => item.Int("resourceId")).Distinct().Count());
    }

    [Fact]
    public void NoOrdinaryPackOrPickOffersACustomCard()
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        var custom = rt.Game.Players.Entries.Select(entry => entry.Key).Where(rt.Game.Rules.Cards.CustomCards.Contains).ToHashSet();
        var store = rt.Game.Store();
        var gold = rt.Game.InUnit(uow => uow.QueryAsync(
            "SELECT pack_id FROM ultimateteam.store_packs WHERE name = '81+ Promo Pack'", r => r.GetInt64(0))).Single();
        for (var opening = 0; opening < 4; opening++)
        {
            store.DeletePile("unassigned");
            store.AddUnopenedPack(gold, "test");
            Assert.Equal(200, rt.CallRaw("POST", $"{G}/purchased/items", new JsonObject { ["packId"] = gold }).Status);
            Assert.DoesNotContain(store.ListItems("unassigned"), item => custom.Contains(item.Int("resourceId")));
        }
    }

    [Fact]
    public void TheCustomCardsPackIsAListedPickOfFiveDifferentCustomCards()
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        var pack = rt.Game.InUnit(uow => uow.QueryAsync("SELECT pack_id FROM ultimateteam.store_packs WHERE name='Custom Cards'", r => r.GetInt64(0))).Single();
        var config = rt.Game.Packs.GetPackConfig(pack);
        Assert.Equal((5L, "custom_cards", "special", 150000L), (config.Int("player_pick_count"), config.Text("resource_pool"),
            config.Text("store_group"), config.Int("price")));
        Assert.Contains(pack, rt.CallObject("GET", $"{G}/store/purchasegroup/all")["purchase"].Objects().Select(tile => tile["id"].L()));
        // Since migration 200 the pick also offers the design cards (the Special Designs Pick merged into it).
        var pool = rt.Game.Rules.Cards.CustomCards.Pick.Concat(rt.Game.Rules.Cards.CustomCards.AllDesigns).ToList();
        Assert.Equal(pool.OrderBy(id => id), rt.Fut.Pools.Named(ResourcePools.CustomCards)!.OrderBy(id => id));
        var store = rt.Game.Store();
        var offeredEver = new HashSet<long>();
        for (var opening = 0; opening < 10; opening++)
        {
            store.DeletePile("unassigned");
            store.AddUnopenedPack(pack, "test");
            var response = rt.CallRaw("POST", $"{G}/purchased/items", new JsonObject { ["packId"] = pack });
            Assert.True(response.Status == 200, $"Custom Cards returned {response.Status}: {response.Body}");
            var choices = Choices(rt);
            Assert.Equal(5, choices.Count);
            Assert.All(choices, id => Assert.Contains(id, pool));
            Assert.Equal(5, choices.Distinct().Count());
            offeredEver.UnionWith(choices);
            var chosen = choices[opening % 5];
            rt.Call("POST", $"{G}/playerpicks/item/{chosen}/select");
            Assert.NotEmpty(store.ItemsWithResource(chosen));
        }
        Assert.True(offeredEver.Count > 20, $"10 picks offered only {offeredEver.Count} different custom cards");
    }
}
