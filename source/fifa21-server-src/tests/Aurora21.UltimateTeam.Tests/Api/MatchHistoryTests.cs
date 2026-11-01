using System.Text.Json.Nodes;
using Aurora21.UltimateTeam.Core.Data.Repositories;
using Aurora21.UltimateTeam.Core.Helpers.Json;
using Aurora21.UltimateTeam.Server.Access;
using Xunit;

namespace Aurora21.UltimateTeam.Tests.Api;

/// <summary>
/// Migration 189: every settled match end is recorded once for its club (the launcher's Overview), with the competition,
/// score, result, the opponent's club and this club's scorers; the overview reports only what was stored.
/// </summary>
public sealed class MatchHistoryTests
{
    private const string G = "/ut/game/fifa21";
    private const long OpponentPersona = 990_001;

    private static long OwnCardItem(TestRuntime rt) => rt.Game.InUnit(uow => uow.QueryAsync("""
        SELECT i.native_item_id FROM ultimateteam.items i JOIN ultimateteam.item_definitions d ON d.definition_id = i.definition_id
        WHERE i.club_id = @club AND i.family_id = 1 AND d.native_resource_id IS NOT NULL ORDER BY i.id LIMIT 1
        """, r => r.GetInt64(0))).Single();

    /// <summary>A second club (the opponent's), copied from this one under another persona and name.</summary>
    private static long AddOpponentClub(TestRuntime rt, string name) => rt.Game.InUnit(async uow =>
    {
        await uow.ExecuteAsync("""
            INSERT INTO ultimateteam.clubs
            SELECT (jsonb_populate_record(NULL::ultimateteam.clubs, to_jsonb(c) || jsonb_build_object(
                'id', 990001, 'persona_id', @persona, 'nucleus_id', 990001, 'display_name', @name, 'sid', 'test-opponent-sid', 'token', 'test-opponent-token'))).*
            FROM ultimateteam.clubs c WHERE c.id = @club
            """, ("persona", OpponentPersona), ("name", name));
        return 990001L;
    });

    /// <summary>A Rivals pairing and a match clock that kicked off a full match ago, as CreateMatch and kickoff leave them.</summary>
    private static void PairForRivals(TestRuntime rt) => rt.Game.InUnit(uow => uow.ExecuteAsync("""
        INSERT INTO ultimateteam.rivals_pending(club_id, game_id, opponent_persona, opponent_rating, created_at)
        VALUES (@club, 77, @persona, 1000, @now)
        ON CONFLICT (club_id) DO UPDATE SET opponent_persona = EXCLUDED.opponent_persona, created_at = EXCLUDED.created_at;
        INSERT INTO ultimateteam.match_clock(club_id, created_at, kickoff_at, opponent_persona, opponent_player)
        VALUES (@club, @now - 1500, @now - 1440, @persona, NULL)
        ON CONFLICT (club_id) DO UPDATE SET created_at = EXCLUDED.created_at, kickoff_at = EXCLUDED.kickoff_at, opponent_persona = EXCLUDED.opponent_persona
        """, ("persona", OpponentPersona), ("now", rt.Game.NowSeconds)));

    private static List<MatchHistoryRow> History(TestRuntime rt) => rt.Game.InUnit(uow => uow.MatchHistoryAsync(100));

    [Fact]
    public void ARivalsMatchIsRecordedOnceWithItsScoreOpponentAndScorers()
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        rt.Game.InUnit(uow => uow.SetDisplayNameAsync("regeed"));
        AddOpponentClub(rt, "kxyn");
        var scorer = OwnCardItem(rt);
        PairForRivals(rt);
        var end = new JsonObject
        {
            ["endReason"] = "WIN", ["matchId"] = 1001, ["secondsPlayed"] = 5461,
            ["myMatchStats"] = new JsonObject { ["goals"] = 3 }, ["opponentMatchStats"] = new JsonObject { ["goals"] = 1 },
            ["items"] = new JsonArray(new JsonObject { ["id"] = scorer, ["goals"] = 2, ["assists"] = 1 }),
        };
        var response = rt.CallRaw("POST", $"{G}/match/end", end.DeepClone());
        Assert.True(response.Status == 200, response.Body.ToJsonString());
        // The same end again (FIFA retries) is a replay: still one row.
        rt.CallRaw("POST", $"{G}/match/end", end.DeepClone());

        var row = Assert.Single(History(rt));
        Assert.Equal("rivals", row.Mode);
        Assert.Equal((3, 1, "win"), (row.GoalsFor, row.GoalsAgainst, row.Outcome));
        Assert.Equal("kxyn", row.OpponentName);
        Assert.Equal(990001, row.OpponentClubId);
        var goal = Assert.Single(row.Scorers);
        Assert.Equal((2L, 1L), (goal.Goals, goal.Assists));
        Assert.True(goal.ResourceId > 0);
    }

    [Fact]
    public void AMatchWithoutACompetitionIsAFriendlyAndANoContestIsNotRecorded()
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        rt.CallRaw("POST", $"{G}/match/end", new JsonObject
        {
            ["endReason"] = "DRAW", ["matchId"] = 2001, ["secondsPlayed"] = 5461,
            ["myMatchStats"] = new JsonObject { ["goals"] = 1 }, ["opponentMatchStats"] = new JsonObject { ["goals"] = 1 },
        });
        rt.CallRaw("POST", $"{G}/match/end", new JsonObject { ["endReason"] = "NO_CONTEST", ["matchId"] = 2002, ["secondsPlayed"] = 30 });
        var row = Assert.Single(History(rt));
        Assert.Equal(("friendly", "draw", 1, 1), (row.Mode, row.Outcome, row.GoalsFor, row.GoalsAgainst));
        Assert.Null(row.OpponentName);
    }

    [Fact]
    public void TheOverviewReportsRecordsHistoryAndTopScorersFromStoredDataOnly()
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        rt.Game.InUnit(uow => uow.SetDisplayNameAsync("regeed"));
        AddOpponentClub(rt, "kxyn");
        var scorer = OwnCardItem(rt);
        PairForRivals(rt);
        rt.CallRaw("POST", $"{G}/match/end", new JsonObject
        {
            ["endReason"] = "LOSS", ["matchId"] = 3001, ["secondsPlayed"] = 5461,
            ["myMatchStats"] = new JsonObject { ["goals"] = 2 }, ["opponentMatchStats"] = new JsonObject { ["goals"] = 4 },
            ["items"] = new JsonArray(new JsonObject { ["id"] = scorer, ["goals"] = 2 }),
        });

        var (clubs, records, matches, scorers) = rt.Game.InUnit(async uow =>
            (await uow.NamedClubsAsync(), await uow.ClubRecordsAsync(), await uow.MatchHistoryAsync(500), await uow.TopScorersAsync(5)));
        var overview = AntiRevivalOverview.Build(rt.Game.Players.Find, clubs, records, matches, scorers, 1_000);
        var accounts = overview["accounts"]!.AsArray().OfType<JsonObject>().ToDictionary(a => a.Str("name"));
        var mine = accounts["regeed"];
        Assert.Equal(1, mine.Obj("history")!.Int("played"));
        Assert.Equal(1, mine.Obj("history")!.Int("loss"));
        Assert.Equal(2, mine.Obj("history")!.Int("goalsFor"));
        Assert.Equal(4, mine.Obj("history")!.Int("goalsAgainst"));
        Assert.Equal(1, mine.Obj("record")!.Int("loss"));
        Assert.Equal(1, mine.Obj("byMode")!.Obj("rivals")!.Int("played"));
        var top = mine["topScorers"]!.AsArray().OfType<JsonObject>().First();
        Assert.Equal(2, top.Int("goals"));
        Assert.False(string.IsNullOrEmpty(top.Str("name")));
        // The opponent's club played no recorded match of its own: nothing is invented for it.
        Assert.Equal(0, accounts["kxyn"].Obj("history")!.Int("played"));
        var match = Assert.Single(overview["matches"]!.AsArray().OfType<JsonObject>());
        Assert.Equal(("rivals", "loss", "kxyn"), (match.Str("mode"), match.Str("outcome"), match.Str("opponent")));
        Assert.NotNull(overview["historySince"]);
    }
}
