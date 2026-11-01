using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Aurora21.UltimateTeam.Core.Data.Repositories;
using Aurora21.UltimateTeam.Core.Helpers.Json;
using Aurora21.UltimateTeam.Core.Services.Store;
using Aurora21.UltimateTeam.Core.Web;
using Xunit;

namespace Aurora21.UltimateTeam.Tests.Api;

/// <summary>
/// Migration 183: the custom 99 RAGEED Icon, the one-time "Rageed Card" pack reserved for the account regeed, and the
/// Promo section's Gold-only lineup, through the real catalogue, Store, pack-opening and content routes.
/// </summary>
public sealed class RageedCardTests
{
    private const string G = "/ut/game/fifa21";
    private const long Rageed = ResourcePools.RageedCardResourceId;

    private static long PackId(TestRuntime rt, string name) =>
        rt.Game.InUnit(uow => uow.QueryAsync("SELECT pack_id FROM ultimateteam.store_packs WHERE name=@name", r => r.GetInt64(0), ("name", name))).Single();

    private static void SignInAs(TestRuntime rt, string account) => rt.Game.InUnit(uow => uow.SetDisplayNameAsync(account));

    private static (int Status, string Body) Open(TestRuntime rt, long packId)
    {
        var response = rt.CallRaw("POST", $"{G}/purchased/items", new JsonObject { ["packId"] = packId });
        return (response.Status, response.Body?.ToJsonString() ?? "");
    }

    private static List<long> Tiles(TestRuntime rt) =>
        rt.CallObject("GET", $"{G}/store/purchasegroup/all")["purchase"].Objects().Select(tile => tile["id"].L()).ToList();

    private static long RageedCopies(TestRuntime rt) =>
        rt.Game.InUnit(uow => uow.ScalarAsync<long>("SELECT count(*) FROM ultimateteam.items i JOIN ultimateteam.item_definitions d ON d.definition_id=i.definition_id WHERE d.native_resource_id=@id",
            ("id", Rageed)));

    // ---------------------------------------------------------------- the card

    [Fact]
    public void TheCardIsANinetyNineStIconForPortugalNamedRageed()
    {
        using var rt = TestRuntime.Create();
        var card = rt.Game.Players.Find(Rageed);
        Assert.NotNull(card);
        Assert.Equal(99, card!.Rating);
        Assert.Equal("ST", card.Text("preferredPosition"));
        Assert.Equal(12, card.Rareflag);                   // FIFA 21's Icon rarity: the game draws its Icon card art
        Assert.Equal(38, card.Int("nation"));              // Portugal
        Assert.Equal(2118, card.Int("leagueId"));          // Icons
        Assert.Equal(112658, card.Int("teamid"));          // Icons
        Assert.Equal("Rageed", card.Text("name"));
        Assert.Equal(190049, card.Int("assetId"));
        // FIFA 21 takes a card's name and portrait slot from its own roster by the player part of the resource id (low 24
        // bits) and shows a blank card for a player part it does not know (migration 185 tried 300001; 187 restored this).
        Assert.Equal(20801, Rageed & 0xFFFFFF);         // an Icon asset (Eusébio's), which FIFA does not name from its roster
        Assert.True(rt.Game.Cards.IsGrantOnly(Rageed));    // no ordinary pack, pick or SBC offers it

        // The relational catalogue holds the same card, with the genuine Icons' card type.
        var row = rt.Game.InUnit(uow => uow.QueryAsync("""
            SELECT d.display_name, p.rating, p.position, n.native_nation_id, t.native_team_id, l.native_league_id, p.card_type_id,
                   (SELECT p2.card_type_id FROM ultimateteam.player_card_definitions p2 JOIN ultimateteam.item_definitions d2 USING (definition_id)
                    WHERE d2.family_id = 1 AND d2.native_resource_id = 37576), p.default_untradeable, p.common_name_override
            FROM ultimateteam.item_definitions d JOIN ultimateteam.player_card_definitions p USING (definition_id)
            JOIN ultimateteam.nations n ON n.nation_id = p.nation_id JOIN ultimateteam.teams t ON t.team_id = p.team_id
            JOIN ultimateteam.leagues l ON l.league_id = p.league_id
            WHERE d.family_id = 1 AND d.native_resource_id = @id
            """, r => (r.GetString(0), r.GetInt32(1), r.GetString(2), r.GetInt64(3), r.GetInt64(4), r.GetInt64(5), r.GetInt64(6), r.GetInt64(7), r.GetBoolean(8), r.GetString(9)),
            ("id", Rageed))).Single();
        Assert.Equal(("Rageed", 99, "ST", 38L, 112658L, 2118L), (row.Item1, row.Item2, row.Item3, row.Item4, row.Item5, row.Item6));
        Assert.Equal(row.Item8, row.Item7);                // the Icon card type
        Assert.True(row.Item9);
        Assert.Equal("Rageed", row.Item10);
    }

    [Fact]
    public void CristianoRonaldosCardsAreUnchanged()
    {
        using var rt = TestRuntime.Create();
        var ronaldo = rt.Game.Players.Find(20801)!;
        Assert.Equal(("Cristiano Ronaldo", 92, 1L, 114153L, 31L, 38L, "ST"),
            (ronaldo.Text("name"), ronaldo.Rating, ronaldo.Rareflag, ronaldo.Int("teamid"), ronaldo.Int("leagueId"), ronaldo.Int("nation"), ronaldo.Text("preferredPosition")));
        // Every one of his cards keeps its own definition; the RAGEED card is a separate definition sharing only the base asset.
        var ids = rt.Game.InUnit(uow => uow.QueryAsync("""
            SELECT d.native_resource_id, d.display_name, p.rating, p.card_type_id FROM ultimateteam.item_definitions d
            JOIN ultimateteam.player_card_definitions p USING (definition_id) WHERE d.family_id = 1 AND d.native_asset_id = 20801 ORDER BY 1
            """, r => (r.GetInt64(0), r.GetString(1), r.GetInt32(2))));
        Assert.All(ids, card => Assert.Equal("Cristiano Ronaldo", card.Item2));
        Assert.DoesNotContain(ids, card => card.Item1 == Rageed);   // migration 184: built on an Icon asset, not his
        Assert.Equal(92, ids.Single(card => card.Item1 == 20801).Item3);
        Assert.Equal(1, rt.Game.InUnit(uow => uow.ScalarAsync<long>("SELECT count(*) FROM ultimateteam.item_definitions WHERE family_id=1 AND native_resource_id=@id", ("id", Rageed))));
    }

    [Fact]
    public void FifaIsSentTheNameRageedWithTheCard()
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        SignInAs(rt, "regeed");
        var store = rt.Game.Store();
        store.DeletePile("unassigned");
        Assert.Equal(200, Open(rt, PackId(rt, "Rageed Card")).Status);
        var item = Assert.Single(store.ListItems("unassigned"));
        // The pack reveal and every later list carry the names, as FIFA's own Icons need.
        var revealed = rt.CallObject("GET", $"{G}/purchased/items")["itemData"].Objects().Single();
        foreach (var shown in new[] { revealed })
        {
            Assert.Equal(Rageed, shown.Int("resourceId"));
            Assert.Equal(190049, shown.Int("assetId"));
            Assert.Equal(("Rageed", "Rageed", "Rageed"), (shown.Text("commonName"), shown.Text("lastName"), shown.Text("firstName")));
            Assert.Equal((99, 12, 38), (shown.Int("rating"), shown.Int("rareflag"), shown.Int("nation")));
        }
        Assert.Equal(Rageed, item.Int("resourceId"));
    }

    [Fact]
    public void TheCardsPortraitIsTheOwnersPhotoAndIsServedToFifa()
    {
        using var rt = TestRuntime.Create();
        var file = Path.Combine(TestRuntime.DataRoot, "custom-playerheads", $"p{Rageed}.dds");
        var bytes = File.ReadAllBytes(file);
        Assert.Equal("DDS DXT5", System.Text.Encoding.ASCII.GetString(bytes, 0, 4) + System.Text.Encoding.ASCII.GetString(bytes, 84, 4));
        Assert.Equal((256, 220), (BitConverter.ToInt32(bytes, 12), BitConverter.ToInt32(bytes, 16)));
        Assert.Equal(128 + 55 * 64 * 16, bytes.Length);
        var head = rt.Router.Handle(new FutRequest("GET", $"/fut/playerheads/g4/single/p{Rageed}.dds", Array.Empty<KeyValuePair<string, string>>(), Array.Empty<byte>()));
        Assert.Equal(200, head.Status);
        Assert.Equal(SHA256.HashData(bytes), SHA256.HashData(head.Body));
    }

    // ---------------------------------------------------------------- the one-time pack

    [Fact]
    public void RageedOpensThePackOnceAndGetsExactlyTheCard()
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        SignInAs(rt, "regeed");
        var packId = PackId(rt, "Rageed Card");
        var store = rt.Game.Store();
        store.DeletePile("unassigned");
        Assert.Contains(packId, Tiles(rt));
        var coins = store.Credits();

        var first = Open(rt, packId);
        Assert.True(first.Status == 200, first.Body);
        var card = Assert.Single(store.ListItems("unassigned"));
        Assert.Equal(Rageed, card.Int("resourceId"));
        Assert.True(card.Bool("untradeable"));
        Assert.Equal(coins - 1, store.Credits());          // one coin

        store.DeletePile("unassigned");
        Assert.DoesNotContain(packId, Tiles(rt));            // no longer listed
        var again = Open(rt, packId);                        // a resent / replayed request
        Assert.Equal(400, again.Status);
        Assert.Contains("purchase limit", again.Body);
        Assert.Empty(store.ListItems("unassigned"));
        Assert.Equal(1, rt.Game.InUnit(uow => uow.ScalarAsync<long>("SELECT purchases FROM ultimateteam.club_pack_purchases WHERE club_id=@club AND pack_id=@pack", ("pack", packId))));
    }

    [Fact]
    public void ConcurrentRequestsOpenThePackOnlyOnce()
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        SignInAs(rt, "regeed");
        var packId = PackId(rt, "Rageed Card");
        rt.Game.Store().DeletePile("unassigned");
        var results = new int[8];
        Parallel.For(0, results.Length, new ParallelOptions { MaxDegreeOfParallelism = results.Length }, index => results[index] = Open(rt, packId).Status);
        Assert.Equal(1, results.Count(status => status == 200));
        Assert.Equal(1, RageedCopies(rt));
    }

    [Fact]
    public void TheLimitSurvivesAServerRestart()
    {
        var first = TestRuntime.Create(marketTarget: 0);
        SignInAs(first, "regeed");
        var packId = PackId(first, "Rageed Card");
        first.Game.Store().DeletePile("unassigned");
        Assert.Equal(200, Open(first, packId).Status);
        Assert.Equal(1, RageedCopies(first));
        var database = first.Detach();

        using var restarted = TestRuntime.Create(connectionString: database, marketTarget: 0);
        Assert.Equal(1, RageedCopies(restarted));            // the card is still owned after the restart
        restarted.Game.Store().DeletePile("unassigned");     // FIFA refuses a pack while the pile holds items
        Assert.DoesNotContain(packId, Tiles(restarted));
        Assert.Equal(400, Open(restarted, packId).Status);
        Assert.Equal(0, RageedCopies(restarted));             // the refusal created nothing
    }

    [Theory]
    [InlineData("kevin")]
    [InlineData("kxyn")]
    [InlineData("")]
    public void OtherAccountsNeitherSeeNorOpenThePack(string account)
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        if (account.Length > 0) SignInAs(rt, account);
        var packId = PackId(rt, "Rageed Card");
        rt.Game.Store().DeletePile("unassigned");
        Assert.DoesNotContain(packId, Tiles(rt));
        var refused = Open(rt, packId);
        Assert.Equal(400, refused.Status);
        Assert.Equal(0, RageedCopies(rt));
    }

    [Fact]
    public void AnAccountNameIsMatchedWithoutCase()
    {
        var config = new JsonObject { ["eligible_accounts"] = new JsonArray("regeed") };
        Assert.True(StoreService.EligibleAccount(config, "Regeed"));
        Assert.False(StoreService.EligibleAccount(config, "regeed2"));
        Assert.False(StoreService.EligibleAccount(config, null));
        Assert.True(StoreService.EligibleAccount(new JsonObject(), null));   // an unrestricted pack: every club
    }

    [Fact]
    public void NoOrdinaryDrawOffersTheCard()
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        var store = rt.Game.Store();
        var gold = PackId(rt, "Premium Gold Pack");
        for (var opening = 0; opening < 25; opening++)
        {
            store.DeletePile("unassigned");
            store.AddUnopenedPack(gold, "test");
            Assert.Equal(200, Open(rt, gold).Status);
        }
        Assert.Equal(0, RageedCopies(rt));
    }

    // ---------------------------------------------------------------- the Promo section

    [Fact]
    public void ThePromoSectionListsGoldPacksOnly()
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        SignInAs(rt, "regeed");
        var tiles = rt.CallObject("GET", $"{G}/store/purchasegroup/all")["purchase"].Objects()
            .Where(tile => tile.Text("group") == "special"
                && tile.Obj("categoryList")!.Int("categoryId") == rt.Game.Packs.Rules.StoreGroups["special"]).ToList();
        Assert.NotEmpty(tiles);
        Assert.All(tiles, tile => Assert.Equal("GOLD", tile.Text("packType")));
        var names = tiles.Select(tile => tile.Text("name")).ToHashSet();
        Assert.Superset(new HashSet<string> { "kxyn Pack", "Rageed Pack", "kevin Pack", "Rageed Card" }, names);
        Assert.DoesNotContain("My Stadium Pack", names);
        // Unlisted, not deleted.
        Assert.Single(rt.Game.InUnit(uow => uow.QueryAsync("SELECT pack_id FROM ultimateteam.store_packs WHERE name='My Stadium Pack'", r => r.GetInt64(0))));
    }

    public static TheoryData<string> PromoPacks => new() { "kxyn Pack", "Rageed Pack", "kevin Pack" };

    [Theory]
    [MemberData(nameof(PromoPacks))]
    public void PromoPacksDrawSpecialPlayersAndEventsAndAlwaysOpen(string name)
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        var store = rt.Game.Store();
        var packId = PackId(rt, name);
        var chances = rt.Game.Packs.GetPackConfig(packId).Obj("category_chances")!;
        Assert.Equal((0.10, 0.12, 0.02), (chances["totw"]!.GetValue<double>(), chances["other_promo"]!.GetValue<double>(), chances["toty"]!.GetValue<double>()));
        var specials = 0;
        for (var opening = 0; opening < 30; opening++)
        {
            store.DeletePile("unassigned");
            store.AddUnopenedPack(packId, "test");
            var response = Open(rt, packId);
            Assert.True(response.Status == 200, $"{name}: {response.Body}");
            var players = store.ListItems("unassigned").Where(item => item.Text("itemType") == "player").ToList();
            Assert.Equal(24, players.Count);   // migration 192
            foreach (var item in players)
            {
                var card = rt.Game.Players.Find(item.Int("resourceId"))!;
                Assert.Equal("gold", rt.Game.Packs.Rules.TierFor(card.Rating));
                Assert.NotEqual(Rageed, item.Int("resourceId"));
                if (card.Rareflag > 1) specials++;
            }
        }
        // 300 rare slots at 24% special odds where the clubs/nations have promo cards; at least some must appear.
        Assert.True(specials > 0, $"{name}: no special players in 30 packs");
    }
}
