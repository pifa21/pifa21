using System.Text.Json.Nodes;
using Pifa21.UltimateTeam.Core.Data.Repositories;
using Pifa21.UltimateTeam.Core.Helpers.Json;
using Pifa21.UltimateTeam.Core.Rules;
using Xunit;

namespace Pifa21.UltimateTeam.Tests.Api;

/// <summary>
/// The day's pool of generated Squad Battles opponents (squad_battles.json <c>pool</c>, 2026-10-29): on a server with no other
/// clubs, every set takes four pool squads, each refresh brings four not faced this week, and every club sees the same pool on a day.
/// </summary>
public sealed class SquadBattlesPoolTests
{
    private const string G = "/ut/game/fifa21";

    /// <summary>Tuesday 2026-09-29 12:00 UTC: week 2960.</summary>
    private const long Tuesday = 1_790_683_200;

    private static List<JsonObject> Tiles(JsonObject list) => list["sqbtOppSquads"]!.AsArray().OfType<JsonObject>().ToList();

    [Fact]
    public void EveryPoolFormationIsOneFifaHasSlotsAndChemistryFor()
    {
        var rules = GameRules.Load(TestRuntime.DataRoot);
        var pool = rules.SquadBattles.Pool;
        using var rt = TestRuntime.Create(marketTarget: 0);
        Assert.True(pool.SquadsPerDay >= 12);
        Assert.All(pool.Formations, formation =>
        {
            Assert.Equal(rt.Game.Rules.Club.Squad.Starters, rules.Draft.FormationPositions(formation)?.Count);
            Assert.True(rt.Game.Chemistry.Formations.ContainsKey(formation), formation);
        });
        // The buckets split the pool into thirds, lowest targets Easy.
        var buckets = SquadBattlesSetRules.Buckets.Select(bucket => pool.BucketIndexes(bucket).ToList()).ToList();
        Assert.Equal(Enumerable.Range(0, pool.SquadsPerDay), buckets.SelectMany(indexes => indexes));
        Assert.True(pool.TargetRating(buckets[0][^1]) < pool.TargetRating(buckets[2][0]));
    }

    [Fact]
    public void APoolSquadIsTheSameAllDayFullOfDistinctBaseCardsAndFollowsItsTheme()
    {
        using var rt = TestRuntime.Create(time: new TestRuntime.FixedTime(Tuesday), marketTarget: 0);
        var squadBattles = rt.Fut.SquadBattles;
        var pool = rt.Game.Rules.SquadBattles.Pool;
        var day = Tuesday / 86400;
        var squads = Enumerable.Range(0, pool.SquadsPerDay).Select(index => squadBattles.PoolSquad(day, index)).ToList();
        Assert.Equal(squads[7].Players, squadBattles.PoolSquad(day, 7).Players);
        Assert.NotEqual(squads[7].Players, squadBattles.PoolSquad(day + 1, 7).Players);
        Assert.Equal(squads.Count, squads.Select(squad => squad.Name).Distinct().Count());
        Assert.True(squads.Select(squad => squad.Formation).Distinct().Count() >= 4);
        Assert.Contains(squads, squad => squad.Theme == "league");
        Assert.Contains(squads, squad => squad.Theme == "nation");

        var starters = rt.Game.Rules.Club.Squad.Starters;
        foreach (var squad in squads)
        {
            Assert.Equal(rt.Game.Rules.SquadBattles.SlotPositions.Count, squad.Players.Count);
            Assert.Equal(squad.Players.Count, squad.Players.Distinct().Count());
            var metas = squad.Players.Select(id => rt.Game.Players.Find(id)!).ToList();
            Assert.All(metas, meta => Assert.True(meta.Rareflag is 0 or 1 && meta.Rating >= rt.Game.Rules.SquadBattles.CandidateMinRating));
            // Each starter plays a position its formation slot accepts (Draft's positions and aliases).
            var positions = rt.Game.Rules.Draft.FormationPositions(squad.Formation)!;
            for (var slot = 0; slot < starters; slot++)
            {
                var accepted = rt.Game.Rules.Draft.PositionAliases.GetValueOrDefault(positions[slot]) ?? [positions[slot]];
                Assert.Contains(metas[slot].Position, accepted);
            }
            if (squad.Theme != "mixed")
            {
                var field = squad.Theme == "league" ? "leagueId" : "nation";
                var common = metas.Take(starters).GroupBy(meta => meta.Int(field)).Max(group => group.Count());
                Assert.True(common >= 8, $"{squad.Name} ({squad.Theme}, target {squad.Target}): only {common} starters share a {field}");
            }
        }
        // The thirds get harder: each bucket's starters rate higher on average than the one before.
        var means = SquadBattlesSetRules.Buckets.Select(bucket => pool.BucketIndexes(bucket)
            .Average(index => squads[index].Players.Take(starters).Average(id => rt.Game.Players.Find(id)!.Rating))).ToList();
        Assert.True(means[0] < means[1] && means[1] < means[2], string.Join(", ", means));
    }

    [Fact]
    public void WithNoOtherClubsEverySetTakesFourPoolSquadsAndARefreshBringsNewOnes()
    {
        var clock = new TestRuntime.MovableTime(Tuesday);
        using var rt = TestRuntime.Create(time: clock, marketTarget: 0);
        var labels = rt.Game.Rules.SquadBattles.Sets.BucketLabels;
        var faced = new HashSet<long>();
        var tiles = Tiles(rt.CallObject("GET", $"{G}/sqbt/user/hub")["sqbtOppSquadList"]!.AsObject());
        for (var refresh = 0; refresh < 4; refresh++)
        {
            var set = rt.Game.InUnit(uow => uow.SquadBattlesSetAsync())!;
            var squads = set.Squads.OfType<JsonObject>().ToList();
            Assert.Equal(4, squads.Count);
            Assert.All(squads, squad => Assert.Equal(0, squad.Int("source")));
            var keys = squads.Select(squad => squad.Int("poolKey")).ToList();
            Assert.All(keys, key => Assert.True(key < 0));
            // No squad twice in a set, and none faced earlier this week.
            Assert.Equal(4, keys.Distinct().Count());
            Assert.DoesNotContain(keys, faced.Contains);
            faced.UnionWith(keys);
            Assert.Equal(["EASY", "HARD", "MEDIUM"], squads.Select(squad => squad.Str("bucket")).Distinct().Order());

            // The tiles show the pool squad's own name, formation and computed chemistry, and its document matches.
            Assert.Equal(squads.Select(squad => squad.Obj("info")!.Str("clubName")), tiles.Select(tile => tile.Str("clubName")));
            foreach (var (squad, tile) in squads.Zip(tiles))
            {
                Assert.Equal(squad.Obj("info")!.Str("formation"), tile.Str("formation"));
                Assert.Equal(labels[squad.Str("bucket")], tile.Str("difficulty"));
                Assert.InRange(tile.Int("chemistry"), 0, 100);
                var document = rt.CallObject("GET", $"{G}/sqbt/user/opponentsquad/{squad.Int("id")}");
                Assert.Equal(tile.Str("formation"), document.Str("formation"));
                Assert.Equal(tile.Int("chemistry"), document.Int("chemistry"));
                Assert.Equal(18, document["players"]!.AsArray().OfType<JsonObject>().Take(18).Count(slot => slot["itemData"] is JsonObject));
            }
            clock.Now += 60;
            tiles = Tiles(rt.CallObject("PUT", $"{G}/sqbt/v2/user/opponents/refresh"));
        }
    }

    [Fact]
    public void WithThePoolOffTheSetFallsBackToTheOpponentPresets()
    {
        var clock = new TestRuntime.FixedTime(Tuesday);
        using var first = TestRuntime.Create(time: clock, marketTarget: 0);
        first.Game.InUnit(work => work.ExecuteAsync("""
            UPDATE ultimateteam.content_rules SET value = '0' WHERE file = 'squad_battles' AND path = '["pool","squadsPerDay"]';
            """));
        using var rt = TestRuntime.Create(connectionString: first.Detach(), time: clock, marketTarget: 0);
        Assert.Equal(0, rt.Game.Rules.SquadBattles.Pool.SquadsPerDay);
        var tiles = Tiles(rt.CallObject("GET", $"{G}/sqbt/user/hub")["sqbtOppSquadList"]!.AsObject());
        var presets = rt.Game.Rules.SquadBattles.Opponents.Select(opponent => opponent.ClubName).ToHashSet();
        Assert.Equal(4, tiles.Count);
        Assert.All(tiles, tile => Assert.Contains(tile.Str("clubName"), presets));
    }
}
