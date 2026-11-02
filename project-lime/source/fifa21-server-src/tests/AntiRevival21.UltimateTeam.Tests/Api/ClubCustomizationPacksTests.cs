using System.Text.Json.Nodes;
using Aurora21.UltimateTeam.Core.Data.Repositories;
using Aurora21.UltimateTeam.Core.Helpers.Json;
using Xunit;

namespace Aurora21.UltimateTeam.Tests.Api;

/// <summary>
/// Migration 186: the Store's Kits tab (FIFA category 5) lists the club customization packs instead of the Token Store's
/// player packs, and each opens through the real Store route into the items it names, priced in coins. Migration 192 merges
/// them into three full-size packs (75 items, packs.json maxPackSize) (Club Identity, My Stadium, Tifo); the merged-away packs leave the Store but still open.
/// </summary>
public sealed class ClubCustomizationPacksTests
{
    private const string G = "/ut/game/fifa21";

    public static TheoryData<string, long> Packs => new()
    {
        { "Club Identity Pack", 75 },
        { "Tifo Pack", 75 },
        { "My Stadium Pack", 75 },
        { "Consumables Pack", 75 },   // migration 193
    };

    /// <summary>The packs migration 192 merged into Club Identity and My Stadium: off the Store, still openable when owned.</summary>
    public static TheoryData<string> Retired => new() { "Club Kits Pack", "Club Badges Pack", "Match Balls Pack", "Stadiums Pack" };

    private static List<JsonObject> KitsTab(TestRuntime rt) => rt.CallObject("GET", $"{G}/store/purchasegroup/all")["purchase"].Objects()
        .Where(tile => tile.Obj("categoryList")?.Int("categoryId") == 5).ToList();

    [Fact]
    public void TheKitsTabListsOnlyTheCustomizationPacks()
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        var names = KitsTab(rt).Select(tile => tile.Text("name")).OrderBy(name => name).ToList();
        Assert.Equal(Packs.Select(row => (string)row[0]).OrderBy(name => name).ToList(), names);
        Assert.All(KitsTab(rt), tile => Assert.True(tile.Int("coins") > 0, $"{tile.Text("name")} has no coin price"));
        // The Token Store's offers are unlisted, not deleted (kept as id reservations).
        var offers = rt.Game.InUnit(uow => uow.QueryAsync("SELECT count(*), count(*) FILTER (WHERE listed) FROM ultimateteam.token_store_listings",
            r => (r.GetInt64(0), r.GetInt64(1)))).Single();
        Assert.True(offers.Item1 > 0);
        Assert.Equal(0, offers.Item2);
    }

    [Theory]
    [MemberData(nameof(Packs))]
    public void EachPackOpensIntoTheItemsItNames(string name, long count)
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        var store = rt.Game.Store();
        var packId = rt.Game.InUnit(uow => uow.QueryAsync("SELECT pack_id FROM ultimateteam.store_packs WHERE name=@name", r => r.GetInt64(0), ("name", name))).Single();
        var config = rt.Game.Packs.GetPackConfig(packId);
        // My Stadium items wait in their own Unassigned pile, which FIFA clears item by item; one opening covers those packs.
        var openings = config.Obj("vanity_pack") is null ? 3 : 1;
        for (var opening = 0; opening < openings; opening++)
        {
            store.DeletePile("unassigned");
            store.AddCredits(Math.Max(0, 60_000 - store.Credits()));
            var before = store.Credits();
            var response = rt.CallRaw("POST", $"{G}/purchased/items", new JsonObject { ["packId"] = packId });
            Assert.True(response.Status == 200, $"{name}: {response.Status} {response.Body}");
            Assert.Equal(before - config.Int("price"), store.Credits());
            var revealed = rt.CallObject("GET", $"{G}/purchased/items")["itemData"].Objects().ToList();
            Assert.Equal(count, revealed.Count);
            Assert.DoesNotContain(revealed, item => item.Text("itemType") == "player");
            if (config.Int("random_consumable_count") > 0)
            {
                // The Consumables Pack (migration 193): 75 consumables, every one different.
                Assert.Equal(75, revealed.Select(item => item.Int("resourceId")).Distinct().Count());
                var consumables = Aurora21.UltimateTeam.Core.Catalog.NonPlayerDropTable.Consumables
                    .SelectMany(pool => rt.Game.Live.Snapshot.Drops.Pool(pool)).Select(drop => drop.Resource).ToHashSet();
                Assert.All(revealed, item => Assert.Contains(item.Int("resourceId"), consumables));
            }
            if (config.Obj("identity_pack") is { } identity)
            {
                long Kind(params string[] types) => revealed.Count(item => types.Contains(item.Text("itemType")));
                Assert.Equal(identity.Int("kits"), Kind("kit"));
                Assert.Equal(identity.Int("badges"), Kind("custom"));   // FIFA's item type for a club badge
                Assert.Equal(identity.Int("balls"), Kind("ball"));
                Assert.Equal(identity.Int("stadiums"), Kind("stadium"));
            }
        }
    }

    [Theory]
    [MemberData(nameof(Retired))]
    public void AMergedPackIsNoLongerSoldButAnOwnedCopyStillOpens(string name)
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        var store = rt.Game.Store();
        var packId = rt.Game.InUnit(uow => uow.QueryAsync("SELECT pack_id FROM ultimateteam.store_packs WHERE name=@name", r => r.GetInt64(0), ("name", name))).Single();
        Assert.DoesNotContain(packId, rt.CallObject("GET", $"{G}/store/purchasegroup/all")["purchase"].Objects().Select(tile => tile.Int("id")));
        store.DeletePile("unassigned");
        store.AddUnopenedPack(packId, "test");
        var response = rt.CallRaw("POST", $"{G}/purchased/items", new JsonObject { ["packId"] = packId });
        Assert.True(response.Status == 200, $"{name}: {response.Status} {response.Body}");
        Assert.NotEmpty(rt.CallObject("GET", $"{G}/purchased/items")["itemData"].Objects());
    }
}
