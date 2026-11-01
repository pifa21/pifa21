using System.Text.Json.Nodes;
using Aurora21.UltimateTeam.Core;
using Aurora21.UltimateTeam.Core.Config;
using Aurora21.UltimateTeam.Core.Data;
using Aurora21.UltimateTeam.Server.Access;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Aurora21.UltimateTeam.Tests.Api;

/// <summary>
/// Portable clubs (migration 190): a club copied to another club slot holds exactly the same content (cards, squads and
/// their players, packs, coins) with new surrogate ids, the source is untouched, and the sync decisions load the newer copy,
/// send the host's copy back, or report a conflict when both changed, always backing up a replaced copy.
/// </summary>
public sealed class ClubTransferTests
{
    private static Task<T> In<T>(GameContext game, Func<UnitOfWork, ValueTask<T>> work) => game.RunAsync("test", work, CancellationToken.None);

    private static async Task<Dictionary<string, long>> ContentAsync(GameContext game) => await In(game, async uow =>
    {
        long Count(string sql) => uow.ScalarAsync<long>(sql).AsTask().GetAwaiter().GetResult();
        return new Dictionary<string, long>
        {
            ["coins"] = Count("SELECT credits FROM ultimateteam.clubs WHERE id=@club"),
            ["items"] = Count("SELECT count(*) FROM ultimateteam.items WHERE club_id=@club"),
            ["players"] = Count("SELECT count(*) FROM ultimateteam.player_items p JOIN ultimateteam.items i ON i.id=p.item_id WHERE i.club_id=@club"),
            ["squads"] = Count("SELECT count(*) FROM ultimateteam.squads WHERE club_id=@club"),
            ["squadPlayers"] = Count("SELECT count(*) FROM ultimateteam.squad_players sp JOIN ultimateteam.squads s ON s.id=sp.squad_id WHERE s.club_id=@club"),
            ["search"] = Count("SELECT count(*) FROM ultimateteam.club_player_search WHERE club_id=@club"),
            ["packs"] = Count("SELECT count(*) FROM ultimateteam.unopened_packs WHERE club_id=@club"),
            // Which card (by native id) sits in which squad slot: equal when squads were rebuilt on the right cards.
            ["squadMap"] = Count("""
                SELECT COALESCE(sum(hashtext(s.native_squad_id::text || ':' || sp.slot_index::text || ':' || COALESCE(i.native_item_id, 0)::text)), 0)
                FROM ultimateteam.squad_players sp JOIN ultimateteam.squads s ON s.id=sp.squad_id
                LEFT JOIN ultimateteam.items i ON i.id=sp.item_id WHERE s.club_id=@club
                """),
        };
    });

    [Fact]
    public async Task AClubCopiedToAnotherSlotHasTheSameContentWithNewIds()
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        rt.Game.Store().AddUnopenedPack(rt.Game.InUnit(uow => uow.ScalarAsync<long>("SELECT min(pack_id) FROM ultimateteam.store_packs")), "test");
        var source = await ContentAsync(rt.Game);
        Assert.True(source["items"] > 0 && source["squadPlayers"] > 0, "the test club needs cards and a squad");
        var schema = await In(rt.Game, uow => ClubTransfer.SchemaVersionAsync(uow));
        var export = await In(rt.Game, uow => ClubTransfer.ExportAsync(uow, "kevin", schema));
        Assert.Equal(export.Fingerprint, (await In(rt.Game, uow => ClubTransfer.ExportAsync(uow, "kevin", schema))).Fingerprint);   // stable

        using var other = await rt.Game.ForPlayerAsync(PlayerIdentity.Of("910777"));
        Assert.NotEqual(rt.Game.ClubId, other.ClubId);
        var result = await In(other, uow => ClubTransfer.ImportAsync(uow, export.Document, schema));
        Assert.Empty(result.Skipped);
        var copied = await ContentAsync(other);
        Assert.Equal(source, copied);
        // New surrogate ids: no item row is shared.
        Assert.Equal(0, rt.Game.InUnit(uow => uow.ScalarAsync<long>("SELECT count(*) FROM ultimateteam.items a JOIN ultimateteam.items b ON a.id=b.id WHERE a.club_id=@a AND b.club_id=@b",
            ("a", rt.Game.ClubId), ("b", other.ClubId))));
        // The source is untouched, and importing the same copy again gives the same club.
        Assert.Equal(export.Fingerprint, (await In(rt.Game, uow => ClubTransfer.ExportAsync(uow, "kevin", schema))).Fingerprint);
        await In(other, uow => ClubTransfer.ImportAsync(uow, export.Document, schema));
        Assert.Equal(source, await ContentAsync(other));
        // A new id equal to the old one keeps its children (live 2026-10-26: a squad that kept its id lost its 22 players):
        // the club's own copy goes back in with the squad sequence set so its first squad gets its old id again.
        var own = await In(other, uow => ClubTransfer.ExportAsync(uow, "kevin", schema));
        await In(other, async uow => await uow.ScalarAsync<long>("""
            SELECT setval(pg_get_serial_sequence('ultimateteam.squads', 'id'), (SELECT min(id) FROM ultimateteam.squads WHERE club_id=@club) - 1)
            """));
        var same = await In(other, uow => ClubTransfer.ImportAsync(uow, own.Document, schema));
        Assert.Empty(same.Skipped);
        Assert.Equal(source, await ContentAsync(other));
        // A file from an older server with the same tables loads (3.0.27 club on a 3.0.28 host); a newer server's file, or
        // one from before the last table change, is refused before anything changes.
        var older = (JsonObject)export.Document.DeepClone();
        older["schemaVersion"] = ClubTransfer.SameClubLayoutSince;
        await In(other, uow => ClubTransfer.ImportAsync(uow, older, schema));
        Assert.Equal(source, await ContentAsync(other));
        foreach (var version in new[] { schema + 1, ClubTransfer.SameClubLayoutSince - 1 })
        {
            var wrong = (JsonObject)export.Document.DeepClone();
            wrong["schemaVersion"] = version;
            await Assert.ThrowsAsync<InvalidDataException>(() => In(other, async uow => await ClubTransfer.ImportAsync(uow, wrong, schema)));
        }
    }

    [Fact]
    public async Task ImportUsesCurrentCardFootballerForStalePortableSquadRows()
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        var schema = await In(rt.Game, uow => ClubTransfer.SchemaVersionAsync(uow));
        var export = await In(rt.Game, uow => ClubTransfer.ExportAsync(uow, "kevin", schema));
        var slot = Assert.IsType<JsonObject>(Assert.IsType<JsonArray>(export.Document["tables"]!["squad_players"])[0]);
        long definition = slot["definition_id"]!.GetValue<long>();
        long footballer = await In(rt.Game, uow => uow.ScalarAsync<long>(
            "SELECT footballer_id FROM ultimateteam.player_card_definitions WHERE definition_id=@definition", ("definition", definition)));
        long stale = await In(rt.Game, uow => uow.ScalarAsync<long>(
            "SELECT min(footballer_id) FROM ultimateteam.footballers WHERE footballer_id<>@footballer", ("footballer", footballer)));
        Assert.NotEqual(footballer, stale);
        slot["footballer_id"] = stale;

        using var destination = await rt.Game.ForPlayerAsync(PlayerIdentity.Of("910777"));
        var result = await In(destination, uow => ClubTransfer.ImportAsync(uow, export.Document, schema));
        Assert.Empty(result.Skipped);
        var references = await In(destination, uow => uow.QueryAsync("""
            SELECT s.footballer_id, p.footballer_id
            FROM ultimateteam.squad_players s
            JOIN ultimateteam.squads q ON q.id=s.squad_id
            JOIN ultimateteam.player_card_definitions p ON p.definition_id=s.definition_id
            WHERE q.club_id=@club AND s.definition_id=@definition
            """, r => (Squad: r.GetInt64(0), Definition: r.GetInt64(1)), ("definition", definition)));
        Assert.NotEmpty(references);
        Assert.All(references, row => Assert.Equal(row.Definition, row.Squad));
    }

    [Fact]
    public async Task Migration206RepairsExistingStaleSquadFootballerReferences()
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        var target = await In(rt.Game, uow => uow.QueryAsync("""
            SELECT s.id, s.squad_id, s.definition_id, p.footballer_id
            FROM ultimateteam.squad_players s
            JOIN ultimateteam.player_card_definitions p ON p.definition_id=s.definition_id
            LIMIT 1
            """, r => (Id: r.GetInt64(0), Squad: r.GetInt64(1), Definition: r.GetInt64(2), Footballer: r.GetInt64(3))));
        Assert.NotEmpty(target);
        var slot = target[0];
        var stale = await In(rt.Game, uow => uow.ScalarAsync<long>("""
            SELECT f.footballer_id FROM ultimateteam.footballers f
            WHERE f.footballer_id <> @footballer
              AND NOT EXISTS (SELECT 1 FROM ultimateteam.squad_players s WHERE s.squad_id=@squad AND s.footballer_id=f.footballer_id)
            LIMIT 1
            """, ("footballer", slot.Footballer), ("squad", slot.Squad)));

        var repaired = await In(rt.Game, async uow =>
        {
            await uow.ExecuteAsync("SET CONSTRAINTS ALL DEFERRED; DELETE FROM ultimateteam.schema_migrations WHERE version=206;");
            await uow.ExecuteAsync("UPDATE ultimateteam.squad_players SET footballer_id=@footballer WHERE id=@id",
                ("footballer", stale), ("id", slot.Id));
            using var stream = typeof(RelationalSchemaBootstrap).Assembly.GetManifestResourceStream(
                "DatabaseSetup/migrations/206-repair-squad-footballer-references.sql")!;
            using var reader = new StreamReader(stream);
            await uow.ExecuteAsync(await reader.ReadToEndAsync());
            return await uow.QueryAsync("""
                SELECT s.footballer_id, p.footballer_id, EXISTS(SELECT 1 FROM ultimateteam.schema_migrations WHERE version=206)
                FROM ultimateteam.squad_players s
                JOIN ultimateteam.player_card_definitions p ON p.definition_id=s.definition_id
                WHERE s.id=@id
                """, r => (Squad: r.GetInt64(0), Definition: r.GetInt64(1), Applied: r.GetBoolean(2)), ("id", slot.Id));
        });
        Assert.Equal((slot.Footballer, slot.Footballer, true), repaired.Single());
        Assert.NotEqual(slot.Footballer, stale);
        Assert.Equal(slot.Definition, await In(rt.Game, uow => uow.ScalarAsync<long>(
            "SELECT definition_id FROM ultimateteam.squad_players WHERE id=@id", ("id", slot.Id))));
    }

    [Fact]
    public async Task SyncLoadsTheNewerCopySendsTheHostCopyBackOrReportsAConflict()
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        var backups = Path.Combine(Path.GetTempPath(), "club-backups-" + Guid.NewGuid().ToString("N"));
        Task<JsonObject> Decide(GameContext game, string mode, JsonObject? mine, string? known = null) =>
            In(game, async uow => await AntiRevivalClubSync.DecideAsync(uow, "kevin", mode, mine, known, backups, NullLogger.Instance));
        string Action(JsonObject reply) => reply["action"]!.GetValue<string>();
        string Version(JsonObject reply) => reply["sync"]!["version"]!.GetValue<string>();
        Task<long> Coins(GameContext game) => In(game, uow => uow.ScalarAsync<long>("SELECT credits FROM ultimateteam.clubs WHERE id=@club"));
        Task AddCoins(GameContext game, long amount) => In(game, async uow => await uow.ExecuteAsync("UPDATE ultimateteam.clubs SET credits = credits + @n WHERE id=@club", ("n", amount)));
        try
        {
            // No file yet: this host's copy becomes the main club; the same file again is "same".
            var adopted = await Decide(rt.Game, "auto", null);
            Assert.Equal("adopted", Action(adopted));
            var file = adopted["club"]!.AsObject();
            Assert.Equal("same", Action(await Decide(rt.Game, "auto", file)));

            // Progress on this host: sent back as a new version.
            await AddCoins(rt.Game, 500);
            var newer = await Decide(rt.Game, "auto", file);
            Assert.Equal("host-newer", Action(newer));
            Assert.NotEqual(Version(adopted), Version(newer));
            file = newer["club"]!.AsObject();
            var coins = await Coins(rt.Game);

            // The same file on a host where this account never played is loaded there, as exactly that version.
            using var elsewhere = await rt.Game.ForPlayerAsync(PlayerIdentity.Of("910888"));
            var loaded = await Decide(elsewhere, "auto", file);
            Assert.Equal(("imported", Version(newer)), (Action(loaded), Version(loaded)));
            Assert.Equal(coins, await Coins(elsewhere));
            Assert.Equal("same", Action(await Decide(elsewhere, "auto", file)));

            // Played elsewhere and saved (a newer version) while the first host did not change: loaded there.
            await AddCoins(elsewhere, 1000);
            var savedElsewhere = await Decide(elsewhere, "save", null, known: Version(loaded));
            Assert.Equal("saved", Action(savedElsewhere));
            var progressed = savedElsewhere["club"]!.AsObject();
            Assert.Equal("imported", Action(await Decide(rt.Game, "auto", progressed)));
            Assert.Equal(coins + 1000, await Coins(rt.Game));

            // Two hosts that each saved their own change are never "the same": a conflict, whatever the generations say.
            await AddCoins(rt.Game, 1);
            var savedHere = await Decide(rt.Game, "save", null, known: Version(progressed));
            await AddCoins(elsewhere, 2);
            var savedThere = await Decide(elsewhere, "save", null, known: Version(savedElsewhere));
            Assert.Equal(savedHere["sync"]!["generation"]!.GetValue<long>(), savedThere["sync"]!["generation"]!.GetValue<long>());
            Assert.NotEqual(Version(savedHere), Version(savedThere));
            var divergent = await Decide(rt.Game, "auto", savedThere["club"]!.AsObject());
            Assert.Equal("conflict", Action(divergent));
            Assert.Equal(coins + 1000 + 1, divergent["host"]!["coins"]!.GetValue<long>());
            Assert.Equal(coins + 1000 + 2, divergent["mine"]!["coins"]!.GetValue<long>());
            Assert.Equal(coins + 1000 + 1, await Coins(rt.Game));   // nothing replaced until the player chooses

            // Each choice works; the replaced copy is backed up.
            var keepHost = await Decide(rt.Game, "useHost", savedThere["club"]!.AsObject());
            Assert.Equal("host-newer", Action(keepHost));
            Assert.Equal(coins + 1000 + 1, keepHost["club"]!["club"]!["credits"]!.GetValue<long>());
            var useMine = await Decide(rt.Game, "useMine", savedThere["club"]!.AsObject());
            Assert.Equal("imported", Action(useMine));
            Assert.Equal(coins + 1000 + 2, await Coins(rt.Game));
            Assert.NotEmpty(Directory.GetFiles(backups, "kevin-*-replaced-by-player-choice.json"));

            // A different copy of the account (another lineage) is a conflict too; save returns the club only when it is new.
            var stranger = (JsonObject)savedThere["club"]!.AsObject().DeepClone();
            stranger["sync"]!["id"] = "another-lineage";
            Assert.Equal("conflict", Action(await Decide(rt.Game, "auto", stranger)));
            var unchanged = await Decide(rt.Game, "save", null, known: Version(useMine));
            Assert.Equal("saved", Action(unchanged));
            Assert.Null(unchanged["club"]);
            Assert.NotNull((await Decide(rt.Game, "save", null, known: "old"))["club"]);
        }
        finally
        {
            if (Directory.Exists(backups)) Directory.Delete(backups, recursive: true);
        }
    }
}
