using System.Text.Json.Nodes;
using Aurora21.UltimateTeam.Core.Data;
using Aurora21.UltimateTeam.Core.Helpers.Json;
using Aurora21.UltimateTeam.Core.Services.Store;
using Aurora21.UltimateTeam.Core.Web;
using Npgsql;
using Xunit;

namespace Aurora21.UltimateTeam.Tests.Api;

/// <summary>
/// Migration 199 (owner requests 2026-10-27): the owner's card designs as rarities 100-102 whose art FIFA downloads
/// from this server, their cards and SBCs, the Custom Icons, the Special Designs, Custom Icons, Red Picks and TOTW store packs, and
/// the league packs leaving the Store.
/// </summary>
public sealed class DesignCardsTests
{
    private const string G = "/ut/game/fifa21";

    private static long Pack(TestRuntime rt, string name) => rt.Game.InUnit(uow => uow.QueryAsync(
        "SELECT pack_id FROM ultimateteam.store_packs WHERE name=@name", r => r.GetInt64(0), ("name", name))).Single();

    private static List<long> StoreTiles(TestRuntime rt) =>
        rt.CallObject("GET", $"{G}/store/purchasegroup/all")["purchase"].Objects().Select(tile => tile["id"].L()).ToList();

    /// <summary>Opens one copy of a pack through FIFA's route; returns what landed in Unassigned.</summary>
    private static List<JsonObject> Open(TestRuntime rt, long pack)
    {
        var store = rt.Game.Store();
        store.DeletePile("unassigned");
        store.AddUnopenedPack(pack, "test");
        var response = rt.CallRaw("POST", $"{G}/purchased/items", new JsonObject { ["packId"] = pack });
        Assert.True(response.Status == 200, $"pack {pack} returned {response.Status}: {response.Body}");
        return store.ListItems("unassigned");
    }

    private static List<long> Choices(TestRuntime rt, long pack)
    {
        var token = Assert.Single(Open(rt, pack));
        return rt.CallObject("POST", $"{G}/item/nontargeted?itemId={token.Int("id")}")["choiceData"]!.AsArray().OfType<JsonObject>()
            .Select(choice => choice.Int("resourceId")).ToList();
    }

    private static uint Fnv1(byte[] data)
    {
        var hash = 0x811C9DC5u;
        foreach (var b in data) hash = (hash * 0x01000193u) ^ b;
        return hash;
    }

    [Fact]
    public void Migration203PutsTheAddedIconsBackOnTheirStandIns()
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        // 202 moved the Davids Icon (251892636) to a reused row (251737); 203 undoes it: Davies' asset and footballer again.
        Assert.Equal(234396, rt.Fut.Items.BuildPlayer(251892636, 1, "club").Int("assetId"));
        var moved = rt.Game.InUnit(uow => uow.QueryAsync(
            "SELECT count(*) FROM ultimateteam.item_definitions WHERE family_id = 1 AND native_asset_id = ANY(@ids)",
            r => r.GetInt64(0), ("ids", new long[] { 251737, 247059, 251738 }))).Single();
        Assert.Equal(0, moved);
    }

    [Fact]
    public async Task Migration205RepairsAnIconLeftOnItsOwnFootballer()
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        // A 3.1.x host: the Kahn Icon (251880703) still on its own footballer (202's row 260699) after 203.
        var own = rt.Game.InUnit(async work =>
        {
            var id = await work.ScalarAsync<long>("SELECT footballer_id FROM ultimateteam.footballers WHERE native_footballer_id = 260699");
            await work.ExecuteAsync("""
                SELECT set_config('ultimateteam.content_publish','on',true);
                UPDATE ultimateteam.player_card_definitions p SET footballer_id = @own
                FROM ultimateteam.item_definitions d WHERE d.definition_id = p.definition_id AND d.family_id = 1 AND d.native_resource_id = 251880703;
                UPDATE ultimateteam.item_definitions SET native_asset_id = 260699 WHERE family_id = 1 AND native_resource_id = 251880703;
                DELETE FROM ultimateteam.schema_migrations WHERE version = 205;
                """, ("own", id));
            return id;
        });
        var sql = File.ReadAllText(Path.Combine(TestRuntime.DataRoot, "..", "..", "..", "database-setup", "migrations", "205-repair-icon-own-players.sql"));
        await using (var source = NpgsqlDataSource.Create(rt.ConnectionString))
        await using (var connection = await source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await using (var command = new NpgsqlCommand(sql, connection, transaction)) await command.ExecuteNonQueryAsync();
            await transaction.CommitAsync();
        }
        var (asset, native) = rt.Game.InUnit(work => work.QueryAsync("""
            SELECT d.native_asset_id, f.native_footballer_id FROM ultimateteam.item_definitions d
            JOIN ultimateteam.player_card_definitions p USING (definition_id) JOIN ultimateteam.footballers f USING (footballer_id)
            WHERE d.family_id = 1 AND d.native_resource_id = 251880703
            """, r => (r.GetInt64(0), r.GetInt64(1)))).Single();
        Assert.Equal((222463L, 222463L), (asset, native));
        Assert.NotEqual(0, own);
    }

    [Fact]
    public async Task Migration210RemovesTheOldCustomIconsFromClubsAndSquads()
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        // Hossam Hassan (251868499), an old Custom Icon, owned and in the first squad slot.
        var native = rt.Fut.Items.MakePlayer(251868499, "club").Int("id");
        rt.Game.InUnit(work => work.ExecuteAsync("""
            UPDATE ultimateteam.squad_players s SET item_id = i.id, definition_id = i.definition_id, footballer_id = p.footballer_id
            FROM ultimateteam.items i JOIN ultimateteam.player_card_definitions p USING (definition_id)
            WHERE i.club_id = @club AND i.native_item_id = @native
              AND s.id = (SELECT min(sp.id) FROM ultimateteam.squad_players sp JOIN ultimateteam.squads q ON q.id = sp.squad_id WHERE q.club_id = @club)
            """, ("native", native)));
        var sql = File.ReadAllText(Path.Combine(TestRuntime.DataRoot, "..", "..", "..", "database-setup", "migrations", "210-remove-old-custom-icons.sql"))
            .Replace("INSERT INTO ultimateteam.schema_migrations(version) VALUES(210);", "");
        await using (var source = NpgsqlDataSource.Create(rt.ConnectionString))
        await using (var connection = await source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await using (var command = new NpgsqlCommand(sql, connection, transaction)) await command.ExecuteNonQueryAsync();
            await transaction.CommitAsync();
        }
        var left = rt.Game.InUnit(work => work.ScalarAsync<long>("""
            SELECT (SELECT count(*) FROM ultimateteam.items i JOIN ultimateteam.item_definitions d USING (definition_id)
                    WHERE d.family_id = 1 AND d.native_resource_id = 251868499)
                 + (SELECT count(*) FROM ultimateteam.squad_players s JOIN ultimateteam.item_definitions d USING (definition_id)
                    WHERE d.family_id = 1 AND d.native_resource_id = 251868499)
            """));
        Assert.Equal(0, left);
    }

    [Fact]
    public void Migration211AddsKevinsGrantOnlyFelixAndTheOwnersIconRatings()
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        var felix = rt.Fut.Items.BuildPlayer(235123468, 1, "club");
        Assert.Equal((99L, 100L, 241L), (felix.Int("rating"), felix.Int("rareflag"), felix.Int("teamid")));
        Assert.True(rt.Game.Cards.IsGrantOnly(235123468));   // no pack, pick, SBC or Draft offers it
        Assert.DoesNotContain(235123468L, rt.Game.Rules.Cards.CustomCards.AllDesigns);
        // The Admin Panel grants it to one account only; every other card (an Icon included) goes to any account.
        Assert.Equal(new long[] { 235123468 }, rt.Game.Rules.Cards.ExclusiveResourceIds.ToArray());
        // Hazard Prime 97, Agüero Baby 89 (down from 90), Xavi Prime unchanged at 97.
        Assert.Equal((97L, 89L, 97L), (rt.Fut.Items.BuildPlayer(201509869, 2, "club").Int("rating"),
            rt.Fut.Items.BuildPlayer(235034103, 3, "club").Int("rating"), rt.Fut.Items.BuildPlayer(201337127, 4, "club").Int("rating")));
    }

    [Fact]
    public void Migration204PutsRiberyAtFcBayern()
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        var card = rt.Fut.Items.BuildPlayer(251814856, 1, "club");
        Assert.Equal((21L, 19L), (card.Int("teamid"), card.Int("leagueId")));
        var sbc = rt.Game.InUnit(uow => uow.QueryAsync("SELECT definition::text FROM ultimateteam.sbc_sets WHERE set_key = 'AR_CUSTOM_251814856'",
            r => r.GetString(0))).Single();
        Assert.Contains("\"clubId\": 21, \"selectionName\": \"FC Bayern\"", sbc);
        Assert.DoesNotContain("Fiorentina", sbc);
    }

    [Fact]
    public void EveryDesignCardHasItsDesignRarityAndTheSbcsPayTheirCards()
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        var custom = rt.Game.Rules.Cards.CustomCards;
        // 40 Custom Icons from migration 199 and 17 more from migration 200 (their own rules key, iconsMore).
        // 201 adds Mahrez in the teal design under its own key, designsMore; add_card.py migrations (218 on) add to the Special Designs pick.
        Assert.Equal((11 + CardMigrations.Designs, 7, 40, 17, 1), (custom.Designs.Count, custom.DesignSbc.Count, custom.Icons.Count, custom.IconsMore.Count, custom.DesignsMore.Count));
        var all = custom.AllDesigns.Concat(custom.DesignSbc).Concat(custom.AllIcons).ToList();
        foreach (var id in all)
        {
            var card = rt.Game.Players.Find(id)!;
            var added = CardMigrations.Rows.Any(row => row.ResourceId == id);   // add_card.py: any design and rating (CardMigrationsTests)
            if (!added) Assert.Contains(card.Rareflag, custom.AllIcons.Contains(id) ? new long[] { 12 } : new long[] { 100, 101, 102 });
            Assert.True(card.Special && card.Bool("untradeable") && (added || card.Rating >= 91));
            Assert.True(rt.Game.Cards.IsGrantOnly(id));
            Assert.NotEqual(0, rt.Game.Cards.AttributeRecordVersion(id));
        }
        // The catalogue holds them with a card type of the new rarity.
        var rarities = rt.Game.InUnit(uow => uow.QueryAsync("""
            SELECT d.native_resource_id, r.native_rareflag FROM ultimateteam.item_definitions d
            JOIN ultimateteam.player_card_definitions p USING (definition_id) JOIN ultimateteam.card_types c ON c.card_type_id = p.card_type_id
            JOIN ultimateteam.native_rarities r ON r.native_rarity_id = c.native_rarity_id
            WHERE d.family_id = 1 AND d.native_resource_id = ANY(@ids)
            """, r => (r.GetInt64(0), r.GetInt64(1)), ("ids", all.ToArray())));
        Assert.Equal(all.Count, rarities.Count);
        Assert.All(rarities, row => Assert.Equal(rt.Game.Players.Find(row.Item1)!.Rareflag, row.Item2));

        var names = custom.DesignSbc.Select(id => rt.Game.Players.Find(id)!).Select(card => card.Text("commonName") is { Length: > 0 } common ? common : card.Text("name"))
            .OrderBy(n => n, StringComparer.Ordinal).ToList();
        Assert.Equal(["Ansu Fati", "Benzema", "Dembélé", "Kane", "Lewandowski", "Ribéry", "Rodri"], names);
        foreach (var id in custom.DesignSbc)
        {
            var set = rt.Game.Sbc.Sets.Single(s => s.Key == $"AR_CUSTOM_{id}");
            Assert.Equal(rt.Game.Players.Find(id)!.Rareflag == 102, rt.Game.Sbc.IsLive(set.Key));   // 208: only Ballon d'Or design SBCs stay live
            var reward = set.Source.Obj("rewards")!.Arr("entries")!.OfType<JsonObject>().Single();
            Assert.Equal(("PLAYER", id), (reward.Text("type"), reward.Obj("attributes")!.Int("resourceId")));
            Assert.Equal([id], rt.Fut.Pools.Named($"custom_card_{id}")!);
            Assert.True(File.Exists(Path.Combine(TestRuntime.DataRoot, "sbc-art", $"AR_CUSTOM_{id}.png")));
            // Ballon d'Or cards (migration 200): 99 rated, three squads to earn.
            var ballonDor = rt.Game.Players.Find(id)!.Rareflag == 102;
            Assert.Equal(ballonDor ? 99 : rt.Game.Players.Find(id)!.Rating, rt.Game.Players.Find(id)!.Rating);
            Assert.Equal(ballonDor ? 3 : 1, set.Challenges.Count);
        }
        // Every design card and Icon shows the player's own photo (custom-playerheads, make-design-portraits.py): no stand-in's
        // or in-game face, and no club badge on an Icon.
        Assert.All(all, id =>
            Assert.True(File.Exists(Path.Combine(TestRuntime.DataRoot, "custom-playerheads", $"p{id}.dds")), $"no portrait for {id}"));
    }

    [Fact]
    public void ACustomIconCarriesItsOwnPlayersNameNotTheRosterStandIns()
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        var names = rt.Game.Rules.Cards.CustomCardNames;
        var khatib = names.Single(entry => entry.Value == "Khatib").Key;
        var diStefano = names.Single(entry => entry.Value == "Di Stéfano").Key;
        foreach (var (id, name) in new[] { (khatib, "Khatib"), (diStefano, "Di Stéfano") })
        {
            var item = rt.Fut.Items.BuildPlayer(id, 1_000_000, "club");
            Assert.Equal((name, name, ""), (item.Text("commonName"), item.Text("lastName"), item.Text("firstName")));
            // FIFA 21 reads the key commonName (CardsDLL key table); the wire item carries it as well as commonname.
            var wire = rt.Fut.Native.PlayerItem(item);
            Assert.Equal(name, wire.Text("commonName"));
            Assert.Equal(name, rt.Fut.Native.NameFields(new JsonObject { ["resourceId"] = id }).Text("commonName"));
        }
        Assert.Equal(76 + 36, names.Count);   // + the Baby / Mid / Prime Icons (208)
    }

    [Fact]
    public void FifaDownloadsTheDesignArtTheTunablesListWithMatchingChecksums()
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        var tunables = rt.CallObject("GET", "/fut/items/images/backgrounds/itemBGs/futitemraritytunables.json");
        var opening = rt.CallObject("GET", "/fut/packs/packopening/packopeningsetting.json");
        foreach (var rarity in new long[] { 100, 101, 102 })
        {
            var entry = tunables["rarities"].Objects().Single(e => e["id"].L() == rarity);
            Assert.Contains(opening["itemList"].Objects(), item => item["rarity"].L() == rarity);
            foreach (var (size, key) in new[] { ("s", "smallItemCRC"), ("c", "collapsedItemCRC"), ("e", "largeItemCRC"), ("j", "jumboItemCRC") })
            {
                var path = $"/fut/items/images/backgrounds/itemBGs/{entry.Text("guid")}/cards_bg_{size}_1_{rarity}_0.dds";
                var response = rt.Router.Handle(new FutRequest("GET", path, [], []));
                Assert.Equal(200, response.Status);
                Assert.Equal(entry[key]!.AsArray()[0]!.GetValue<long>(), Fnv1(response.Body));
            }
        }
        // The designs' names (FIFA 21 has none: "*PLAYER_RARITY_100" on an SBC reward) come with the client's string file.
        var strings = System.Text.Encoding.UTF8.GetString(rt.Router.Handle(new FutRequest("GET", "/fut/packs/loc/storepackdescriptions.en_gb.xml", [], [])).Body);
        Assert.Contains("resname=\"PLAYER_RARITY_100\"><source>AR Red</source>", strings);
        Assert.Contains("resname=\"Player_Rarity_102\"><source>AR Ballon d'Or</source>", strings);
    }

    [Fact]
    public void TheNewStorePacksSellAndOpenAndTheLeaguePacksAreGone()
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        var tiles = StoreTiles(rt);
        foreach (var league in new[] { "Premier League Pack", "LaLiga Pack", "Serie A Pack", "Bundesliga Pack", "Ligue 1 Pack", "Rest of World Pack" })
            Assert.DoesNotContain(Pack(rt, league), tiles);

        // Custom Cards (migration 200: the Special Designs Pick merged into it): its pool holds the custom cards and the design
        // cards, never an SBC card; the Special Designs Pick and the TOTW Pack have left the Store.
        Assert.DoesNotContain(Pack(rt, "Special Designs Pick"), tiles);
        Assert.DoesNotContain(Pack(rt, "TOTW Pack"), tiles);
        var custom = Pack(rt, "Custom Cards");
        Assert.Contains(custom, tiles);
        var pool = rt.Game.Rules.Cards.CustomCards.Pick.Concat(rt.Game.Rules.Cards.CustomCards.AllDesigns).ToHashSet();
        Assert.Equal(pool.OrderBy(id => id), rt.Fut.Pools.Named(ResourcePools.CustomCards)!.OrderBy(id => id));
        for (var opening = 0; opening < 5; opening++)
        {
            var choices = Choices(rt, custom);
            Assert.Equal(5, choices.Distinct().Count());
            Assert.All(choices, id => Assert.Contains(id, pool));
        }

        // Custom Icons (migration 208): back in the Store with the Baby / Mid / Prime Icons in the green Icon design (rarity 101).
        var iconsPack = Pack(rt, "Custom Icons");
        Assert.Contains(iconsPack, tiles);
        var versions = rt.Game.Rules.Cards.CustomCards.IconVersions;
        Assert.Equal(36 + 15, versions.Count);   // + Puskás, Čech, Vidić, Cole and Torres (212)
        Assert.All(versions, id => Assert.Equal(101, rt.Game.Players.Find(id)!.Rareflag));
        var iconChoices = Choices(rt, iconsPack);
        Assert.Equal(5, iconChoices.Distinct().Count());
        Assert.All(iconChoices, id => Assert.Contains(id, versions));

        // Red & TOTW Picks (migration 200: the TOTW Pack merged into the Red Picks, 750,000 coins): 1 of 5 FUT Champions red or
        // Team of the Week cards rated 84+; over several openings both kinds come up.
        var red = Pack(rt, "Red & TOTW Picks (1 of 5)");
        Assert.Contains(red, tiles);
        Assert.Equal(750000, rt.Game.Packs.GetPackConfig(red).Int("price"));
        var seen = new HashSet<long>();
        for (var opening = 0; opening < 8; opening++)
        {
            var picks = Choices(rt, red);
            Assert.Equal(5, picks.Distinct().Count());
            Assert.All(picks, id => Assert.True(rt.Game.Players.Find(id) is { Rareflag: 18 or 3, Rating: >= 84 }, $"{id} is not a red or TOTW 84+"));
            seen.UnionWith(picks.Select(id => rt.Game.Players.Find(id)!.Rareflag));
        }
        Assert.Equal(new long[] { 3, 18 }, seen.Order());
    }
}
