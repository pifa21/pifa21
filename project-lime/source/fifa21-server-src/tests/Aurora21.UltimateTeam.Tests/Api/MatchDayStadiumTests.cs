using System.Text.Json.Nodes;
using Aurora21.UltimateTeam.Core.Helpers.Json;
using Xunit;

namespace Aurora21.UltimateTeam.Tests.Api;

/// <summary>Owned stadium cards on Match Day and the home venue (Python server ca228bc, e2e098f).</summary>
public sealed class MatchDayStadiumTests
{
    private const string G = "/ut/game/fifa21";

    private static JsonObject Slot(JsonObject stadium, long slotId) =>
        stadium["tiers"]![0]!["slots"]!.AsArray().OfType<JsonObject>().Single(slot => slot.Int("slotId") == slotId);

    private static JsonObject Item(JsonObject stadium, long slotId) => Slot(stadium, slotId)["itemData"]!.AsObject();

    private static JsonObject Save(TestRuntime rt, params (long Slot, long Item)[] bindings) =>
        rt.CallObject("PUT", $"{G}/stadium", new JsonObject
        {
            ["tiers"] = new JsonArray(new JsonObject
            {
                ["tier"] = 1,
                ["slots"] = new JsonArray(bindings.Select(b => (JsonNode?)new JsonObject { ["slotId"] = b.Slot, ["itemId"] = b.Item }).ToArray()),
            }),
        });

    [Fact]
    public void AnEquippedStadiumCardIsTheHomeVenueAndTheDefaultStaysPickable()
    {
        // Pack 97 copies the retired identity pack (migration 053 pack 66; migration 097 removed it from the store).
        using var rt = TestRuntime.Create(marketTarget: 0, seedSql: """
            INSERT INTO ultimateteam.store_packs(pack_id,kind,enabled,name,price,size,gold_weight,silver_weight,bronze_weight,
                rare_slots,store_group,identity_pack,always_present)
            VALUES(97,'store',true,'Synthetic identity pack',10000,12,100,0,0,0,'gold','{"balls": 2, "badges": 3, "kits": 4, "stadiums": 3}',true)
            """);
        rt.Game.Store().AddCredits(1_000_000);
        var venues = rt.Game.Rules.Club.Venues;
        var stadium = rt.CallObject("GET", $"{G}/stadium");
        var defaultStadium = Item(stadium, 5);
        Assert.Equal(venues.DefaultVenueId, defaultStadium.Int("assetId"));
        // Names are FIFA localisation keys, which it looks up (plain text showed with a leading asterisk).
        Assert.Equal($"StadiumName_{venues.DefaultVenueId}", defaultStadium.Text("name"));
        Assert.All(new[] { 3L, 4L, 2L }, slot => Assert.Equal($"TeamName_Abbr15_{Item(stadium, slot).Int("teamid")}", Item(stadium, slot).Text("name")));
        Assert.Equal(venues.DefaultVenueId, rt.Game.InUnit(uow => rt.Fut.Club.HomeVenueAsync(uow)));

        // The identity pack holds three stadium cards and three badges; move them to the club.
        rt.CallObject("POST", $"{G}/purchased/items", new JsonObject { ["packId"] = 97, ["currency"] = "COINS" });
        var opened = rt.Game.Store().ListItems("unassigned");
        rt.Call("PUT", $"{G}/item", new JsonObject { ["itemData"] = new JsonArray(opened.Select(item => (JsonNode?)new JsonObject
        {
            ["id"] = item.Int("id"), ["pile"] = "club",
        }).ToArray()) });
        var card = opened.First(item => item.Text("itemType") == "stadium");
        var badge = opened.First(item => item.Text("itemType") == "custom");
        Assert.True(venues.IsMatchVenue(card.Int("assetId")));

        var saved = Save(rt, (5, card.Int("id")), (2, badge.Int("id")));

        // Slot 5 holds the owned card, whose assetId FIFA loads as the venue.
        Assert.Equal((card.Int("id"), card.Int("assetId")), (Item(saved, 5).Int("id"), Item(saved, 5).Int("assetId")));
        Assert.Equal(card.Int("assetId"), saved.Int("stadiumId"));
        Assert.Equal(badge.Int("id"), Item(saved, 2).Int("id"));
        Assert.Equal(card.Int("assetId"), rt.Game.InUnit(uow => rt.Fut.Club.HomeVenueAsync(uow)));

        // The stadium picker lists the club's own default card, free, next to the other owned cards.
        var picker = rt.CallObject("GET", $"{G}/club?type=equippables&excldef={card.Int("resourceId")}&count=90")["itemData"]!.AsArray().OfType<JsonObject>().ToList();
        Assert.All(picker, item => Assert.Equal("stadium", item.Text("itemType")));
        Assert.Contains(picker, item => item.Int("id") == defaultStadium.Int("id") && item.Text("itemState") == "free");
        Assert.DoesNotContain(picker, item => item.Int("id") == card.Int("id"));
        Assert.Equal(3, picker.Count); // the default card and the other two owned cards

        // PUT /item with the club's own badge (a virtual item) puts it back on Match Day.
        var defaultBadge = rt.Game.Rules.Club.RenderedDefaultActiveItems(1).Single(item => item.Text("itemState") == "activeBadge").Int("id");
        var item = rt.CallObject("PUT", $"{G}/item", new JsonObject { ["itemData"] = new JsonArray(new JsonObject { ["id"] = defaultBadge, ["itemState"] = "activeBadge" }) });
        Assert.True(item["itemData"]![0]!["success"]!.GetValue<bool>());
        Assert.Equal(defaultBadge, Item(rt.CallObject("GET", $"{G}/stadium"), 2).Int("id"));

        // Going back to the default card frees the owned one and plays in the FUT Stadium again.
        var restored = Save(rt, (5, defaultStadium.Int("id")));
        Assert.Equal(defaultStadium.Int("id"), Item(restored, 5).Int("id"));
        Assert.Equal(venues.DefaultVenueId, rt.Game.InUnit(uow => rt.Fut.Club.HomeVenueAsync(uow)));
        Assert.Equal("free", rt.Game.Store().ListItems().Single(item => item.Int("id") == card.Int("id")).Text("itemState"));
    }

    private static List<JsonObject> Owned(TestRuntime rt, params long[] subtypes) =>
        rt.CallObject("POST", $"{G}/club", new JsonObject { ["type"] = "equippables", ["count"] = 500, ["vanitySubTypeIds"] = new JsonArray(subtypes.Select(s => (JsonNode?)s).ToArray()) })
            ["itemData"]!.AsArray().OfType<JsonObject>().ToList();

    /// <summary>The New Items pile (GET /purchased/items): where FIFA lands a pack's reveal and an objective claim's items.</summary>
    private static List<JsonObject> Pile(TestRuntime rt) =>
        rt.CallObject("GET", $"{G}/purchased/items")["itemData"]!.AsArray().OfType<JsonObject>().ToList();

    /// <summary>The pile screen's confirm, in the shape the client sends: keep these items (swap 0, tradeId 0).</summary>
    private static void Keep(TestRuntime rt, IEnumerable<JsonObject> items) =>
        rt.Call("PUT", $"{G}/item", new JsonObject { ["itemData"] = new JsonArray(items.Select(item => (JsonNode?)new JsonObject
        {
            ["id"] = item.Int("id"), ["pile"] = "club", ["swap"] = 0, ["tradeId"] = 0,
        }).ToArray()) });

    private static void Claim(TestRuntime rt, string path) => rt.Call("POST", $"{G}/scmp/campaign/{path}");

    private static void PlayMatches(TestRuntime rt, int count)
    {
        for (var match = 0; match < count; match++)
        {
            rt.Game.InUnit(uow => rt.Fut.Objectives.RecordMatchAsync(uow, 1, 0, draft: false));
        }
    }

    /// <summary>
    /// My Stadium with FIFA's own slot ids and labels in four sections, every slot open to edit from the start and every
    /// stadium choosable (owner, 2026-10-26: as if every Stadium Development objective were complete; retail opened the
    /// locked slots and the upper stadiums with those objectives). A new club owns the two starter items.
    /// </summary>
    [Fact]
    public void ANewClubCanEditEveryStadiumSlotAndChooseAnyStadium()
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        var rules = rt.Game.Rules.Club;
        var stadium = rt.CallObject("GET", $"{G}/stadium");
        var slots = stadium["tiers"]![0]!["slots"]!.AsArray().OfType<JsonObject>().ToList();
        Assert.Equal(36, slots.Count);
        Assert.Equal(("FUT_STADIUM_TIFO_EAST", 1L), (Slot(stadium, 6).Text("slotName"), Slot(stadium, 6).Int("stadiumArea")));
        Assert.Equal(("FUT_STADIUM_PROP_1", 2L), (Slot(stadium, 27).Text("slotName"), Slot(stadium, 27).Int("stadiumArea")));
        Assert.Equal("FUT_STADIUM_CLUB_ANTHEM", Slot(stadium, 39).Text("slotName"));
        Assert.All(slots, slot => Assert.False(slot.Bool("locked"), $"slot {slot.Int("slotId")} is locked"));

        // Only the two starter items are owned; nothing is equipped.
        var all = Owned(rt, rules.Vanity.Catalogue.Keys.ToArray());
        Assert.Equal(rules.Vanity.StarterItems.Select(item => (item.Subtype, item.Asset)).Order(), all.Select(item => (item.Int("cardsubtypeid"), item.Int("assetId"))).Order());
        Assert.All(slots.Where(slot => slot.Int("slotId") > 5), slot => Assert.Null(slot["itemData"]));
        var tifo = all.Single(item => item.Int("cardsubtypeid") == 500).Int("id");
        Assert.Equal(tifo, Item(Save(rt, (6, tifo)), 6).Int("id"));

        // Loading the campaign grants Stadium Development's items (free); they wait in the New Items pile until kept, and
        // a kept anthem goes straight into the anthem slot, which retail kept closed until the first match.
        rt.CallObject("GET", $"{G}/scmp/campaign/active");
        Keep(rt, Pile(rt));
        var kept = Owned(rt, 516);
        Assert.NotEmpty(kept);
        rt.Call("PUT", $"{G}/item", new JsonObject { ["itemData"] = new JsonArray(new JsonObject { ["id"] = kept[0].Int("id"), ["itemState"] = "vanitySlot39" }) });
        Assert.Equal(kept[0].Int("id"), Item(rt.CallObject("GET", $"{G}/stadium"), 39).Int("id"));

        // The match squad's My Stadium document (the Rivals pre-match fetch) shows every slot open, with its item.
        var matchStadium = rt.CallObject("GET", $"{G}/squad/active/user/{rt.Game.Config.PersonaId}?includeMyStadium=1")["myStadiumInfo"]!.AsObject();
        Assert.False(Slot(matchStadium, 38).Bool("locked"));
        Assert.Equal(kept[0].Int("id"), Item(matchStadium, 39).Int("id"));

        // One card fills one slot, so moving the tifo to Main Stand Lower empties TIFO EAST.
        var moved = Save(rt, (35, tifo));
        Assert.Equal(tifo, Item(moved, 35).Int("id"));
        Assert.Null(Slot(moved, 6)["itemData"]);

        // Every FUT Stadium tier can be chosen at once.
        foreach (var venue in rules.Venues.FutStadiums)
        {
            rt.Call("PUT", $"{G}/stadium", new JsonObject { ["selectedStadiumId"] = venue });
            Assert.Equal(venue, rt.Game.InUnit(uow => rt.Fut.Club.HomeVenueAsync(uow)));
        }
    }

    /// <summary>No My Stadium item is the old flat common bronze: each carries its rarity.</summary>
    [Fact]
    public void StadiumItemsCarryTheirRarity()
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        var vanity = rt.Game.Rules.Club.Vanity;
        Assert.All(vanity.Items(), item => Assert.True(vanity.RarityOf(item.Subtype, item.Asset).Rating >= 75, $"{item.Subtype}/{item.Asset} is not gold"));
        var nickname = rt.Fut.Vanity.Item(vanity.ItemIdOf(518, vanity.Catalogue[518][0])!.Value, new Dictionary<long, long>());
        var paint = rt.Fut.Vanity.Item(vanity.ItemIdOf(509, vanity.Catalogue[509][0])!.Value, new Dictionary<long, long>());
        Assert.Equal((80L, 0L), (nickname.Int("rating"), nickname.Int("rareflag")));
        Assert.Equal((80L, 1L), (paint.Int("rating"), paint.Int("rareflag")));
    }

    /// <summary>Every locked slot is opened by exactly one Stadium Development reward, and every reward pack has items to give.</summary>
    [Fact]
    public void StadiumDevelopmentOpensEveryLockedSlot()
    {
        var rules = Aurora21.UltimateTeam.Core.Rules.GameRules.Load(TestRuntime.DataRoot);
        var locked = rules.Club.MyStadiumSlots.Where(slot => slot.Locked).Select(rules.Club.SlotIdOf).Order().ToList();
        var rewards = rules.Objectives.GrindGroups.Where(group => group.Id is 20 or 21 or 22)
            .SelectMany(group => group.Objectives.Select(objective => objective.Award).Append(group.Award)).ToList();
        Assert.Equal(locked, rewards.SelectMany(reward => reward.UnlockSlots).Order());
        Assert.All(rewards.Where(reward => reward.Vanity is not null), reward =>
            Assert.True(reward.Vanity!.Subtypes.Sum(subtype => rules.Club.Vanity.Catalogue.GetValueOrDefault(subtype)?.Count ?? 0) >= reward.Vanity.Count, reward.Vanity.Name));
    }

    /// <summary>
    /// Pack 83 as migration 123 made it, six My Stadium slots: these tests follow My Stadium items through the pile, keeping,
    /// locked slots and draws that never repeat with that small pack. Migration 192's full-size pack (25 stadiums and 50 My
    /// Stadium items) is ClubCustomizationPacksTests'.
    /// </summary>
    private const string SixSlotMyStadiumPack = """
        SELECT set_config('ultimateteam.content_publish', 'on', false);
        UPDATE ultimateteam.store_packs SET size = 6, price = 5000, identity_pack = NULL, vanity_pack = '{"slots": [
            {"subtypes": [506]}, {"subtypes": [505]}, {"subtypes": [518]}, {"subtypes": [517]},
            {"subtypes": [500], "pools": [{"weight": 1, "min": 6800000, "max": 6809999}]},
            {"subtypes": [500], "pools": [{"weight": 70, "min": 6800000, "max": 6809999}, {"weight": 30, "max": 6799999}]}
        ]}'::jsonb WHERE pack_id = 83;
        SELECT set_config('ultimateteam.content_publish', '', false);
        """;

    /// <summary>
    /// The store's My Stadium Pack (pack 83, migration 123): six unowned items, one per slot (line paint, mow pattern,
    /// nickname, goal song, two tifos), never a reward-only item; rewards draw only from the reward-only lists.
    /// </summary>
    [Fact]
    public void TheMyStadiumPackSellsWhatRewardsDoNot()
    {
        using var rt = TestRuntime.Create(marketTarget: 0, seedSql: SixSlotMyStadiumPack);
        var vanity = rt.Game.Rules.Club.Vanity;
        var seen = new HashSet<long>();
        for (var open = 0; open < 3; open++)
        {
            var items = rt.Fut.Packs.CreatePack(83).Arr("itemData")!.OfType<JsonObject>().ToList();
            Assert.Equal(new long[] { 500, 500, 505, 506, 517, 518 }, items.Select(item => item.Int("cardsubtypeid")).Order());
            Assert.All(items, item => Assert.False(vanity.IsRewardOnly(item.Int("cardsubtypeid"), item.Int("assetId"))));
            Assert.All(items, item => Assert.True(seen.Add(item.Int("id")), "a pack never repeats an owned item"));
        }
        // The draws wait in the New Items pile (never twice in a pack, never re-drawn while waiting); keeping them moves
        // them to My Stadium.
        Assert.Equal(18, Pile(rt).Count);
        Keep(rt, Pile(rt));
        Assert.Subset(Owned(rt, 500, 505, 506, 517, 518).Select(item => item.Int("id")).ToHashSet(), seen);

        // Stadium Development (granted free when the campaign loads) pays reward-only tifos the pack never sells.
        rt.CallObject("GET", $"{G}/scmp/campaign/active");
        Keep(rt, Pile(rt));
        var rewardTifos = Owned(rt, 500).Where(item => !seen.Contains(item.Int("id")) && !vanity.StarterItems.Any(s => s.Subtype == 500 && s.Asset == item.Int("assetId"))).ToList();
        Assert.NotEmpty(rewardTifos);
        Assert.All(rewardTifos, item => Assert.True(vanity.IsRewardOnly(500, item.Int("assetId"))));
    }

    /// <summary>
    /// A My Stadium pack's items are handled like any pile's (live 10-03: the pile screen's keep-all confirm failed with
    /// a server error — the equip path refused the locked-category items and a failed move tears the client's flow down —
    /// and the pile FIFA re-listed never held them): they wait in the New Items pile, worth nothing and never drawn
    /// twice; keeping them moves them to My Stadium, and every slot takes its kept item at once.
    /// </summary>
    [Fact]
    public void PackedStadiumItemsWaitInThePileAndEquipWhenTheirSlotOpens()
    {
        using var rt = TestRuntime.Create(marketTarget: 0, seedSql: SixSlotMyStadiumPack);
        var packed = rt.Fut.Packs.CreatePack(83).Arr("itemData")!.OfType<JsonObject>().ToList();
        Assert.Equal(6, packed.Count);
        var packedIds = packed.Select(item => item.Int("id")).ToHashSet();

        // The six wait in the New Items pile — that is the screen FIFA opens after the reveal. (A pile card carries no
        // pile field: the endpoint itself is the pile.)
        var pile = Pile(rt);
        Assert.Equal(packedIds, pile.Select(item => item.Int("id")).ToHashSet());

        // While they wait they are not in My Stadium yet, the store refuses another pack until they are dealt with, and
        // a new draw still cannot repeat one of them.
        Assert.DoesNotContain(Owned(rt, 505, 506, 517, 518), item => packedIds.Contains(item.Int("id")));
        Assert.Equal(471, rt.CallRaw("POST", $"{G}/purchased/items", new JsonObject { ["packId"] = 83, ["currency"] = "COINS" }).Status);
        var again = rt.Fut.Packs.CreatePack(83).Arr("itemData")!.OfType<JsonObject>().ToList();
        Assert.All(again, item => Assert.DoesNotContain(item.Int("id"), packedIds));

        // A waiting item quick sells for nothing: one of the second draw's tifos goes while it waits, the rest are kept.
        var discarded = again.First(item => item.Int("cardsubtypeid") == 500).Int("id");
        var sold = rt.CallObject("POST", "/ut/delete/game/fifa21/item", new JsonObject { ["itemId"] = discarded });
        Assert.Contains(discarded, sold["items"]!.AsArray().OfType<JsonObject>().Select(item => item.Int("id")));
        Assert.DoesNotContain(discarded, Pile(rt).Select(item => item.Int("id")));

        // The pile screen's confirm (the client's exact shape) keeps them; the pile empties and My Stadium holds all of them.
        Keep(rt, Pile(rt));
        Assert.Empty(Pile(rt));
        Assert.Subset(Owned(rt, 500, 505, 506, 517, 518).Select(item => item.Int("id")).ToHashSet(), packedIds);
        Assert.DoesNotContain(discarded, Owned(rt, 500, 505, 506, 517, 518).Select(item => item.Int("id")));

        // Every slot is open (3.0.27): the kept mow pattern equips at once, as a kept tifo does into TIFO EAST.
        var mow = packed.Single(item => item.Int("cardsubtypeid") == 505);
        Assert.False(Slot(rt.CallObject("GET", $"{G}/stadium"), 10).Bool("locked"));
        Assert.Equal(mow.Int("id"), Item(Save(rt, (10, mow.Int("id"))), 10).Int("id"));
        var tifo = packed.First(item => item.Int("cardsubtypeid") == 500);
        rt.Call("PUT", $"{G}/item", new JsonObject { ["itemData"] = new JsonArray(new JsonObject { ["id"] = tifo.Int("id"), ["itemState"] = "vanitySlot6" }) });
        Assert.Equal(tifo.Int("id"), Item(rt.CallObject("GET", $"{G}/stadium"), 6).Int("id"));
    }

    /// <summary>Every reward pack has enough reward-only items, and the catalogue holds every goal song FIFA 21 ships.</summary>
    [Fact]
    public void RewardPoolsCoverTheRewardsAndEveryGoalSongIsCatalogued()
    {
        var rules = Aurora21.UltimateTeam.Core.Rules.GameRules.Load(TestRuntime.DataRoot);
        var vanity = rules.Club.Vanity;
        var rewards = rules.Objectives.GrindGroups.SelectMany(group => group.Objectives.Select(objective => objective.Award).Append(group.Award))
            .Where(reward => reward.Vanity is not null).ToList();
        foreach (var (subtype, assets) in vanity.RewardOnly)
        {
            var needed = rewards.Where(reward => reward.Vanity!.Subtypes.Contains(subtype)).Sum(reward => reward.Vanity!.Count);
            Assert.True(assets.Count >= needed, $"rewardOnly {subtype}: {assets.Count} for {needed}");
            Assert.All(assets, asset => Assert.Contains(asset, vanity.Catalogue[subtype]));
        }
        // cards_ng_db CustomizableGoalMusic ships 48 rows (item ids 501-565 with gaps); every one is a goal song item.
        Assert.Equal(48, vanity.Catalogue[517].Count);
        Assert.Equal(13, vanity.UnassignedTifos["animated"].Count);
    }
}
