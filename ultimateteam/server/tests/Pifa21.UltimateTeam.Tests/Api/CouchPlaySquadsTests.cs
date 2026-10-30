using System.Text.Json.Nodes;
using Xunit;

namespace Pifa21.UltimateTeam.Tests.Api;

/// <summary>
/// FUT Friendlies Couch Play's squad list and chosen squad, in the shapes CardsDLL parses (couch-play-contract.md): a bare
/// array of categories holding leagues of squad summaries, then the chosen squad as the same document Squad Battles serves.
/// </summary>
public sealed class CouchPlaySquadsTests
{
    private const string List = "/ut/game/fifa21/houserules/user/squads/offline/lite?categoryNames=COMMUNITY,TOTW,FIFA&nations=14,18";

    private static readonly string[] SummaryFields =
        ["squadId", "squadName", "clubAbbr", "rating", "attRating", "midRating", "defRating", "chemistry", "badgeId", "estDate"];

    [Fact]
    public void TheListIsABareArrayOfCategoriesInTheShapeFifaParses()
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        var list = Assert.IsType<JsonArray>(rt.Call("GET", List));
        // FIFA (real club) squads are not offered.
        Assert.Equal(["COMMUNITY", "TOTW"], list.Select(category => (string)category!["category"]!));
        foreach (var category in list.Select(node => node!.AsObject()))
        {
            Assert.Equal(["category", "nationId", "leagues"], category.Select(field => field.Key));
            Assert.Equal(14, (long)category["nationId"]!);
            var league = Assert.Single(category["leagues"]!.AsArray())!.AsObject();
            Assert.Equal(["leagueId", "squads"], league.Select(field => field.Key));
            var squads = league["squads"]!.AsArray();
            Assert.NotEmpty(squads);
            foreach (var squad in squads.Select(node => node!.AsObject()))
            {
                Assert.Equal(SummaryFields, squad.Select(field => field.Key));
                // CardsDLL copies squadName into 33 bytes and clubAbbr into 5.
                Assert.InRange(((string)squad["squadName"]!).Length, 1, 32);
                Assert.InRange(((string)squad["clubAbbr"]!).Length, 1, 4);
                foreach (var field in SummaryFields.Except(["squadName", "clubAbbr"]))
                    Assert.Equal(System.Text.Json.JsonValueKind.Number, squad[field]!.GetValueKind());
            }
        }
        // Community squads are the week's Squad Battles tiles, with the same ids, names, ratings and chemistry.
        var community = list[0]!["leagues"]![0]!["squads"]!.AsArray().Select(node => node!.AsObject()).ToList();
        var tiles = rt.CallObject("GET", "/ut/game/fifa21/sqbt/user/hub")["sqbtOppSquadList"]!["sqbtOppSquads"]!.AsArray()
            .Select(node => node!.AsObject()).ToList();
        Assert.Equal(tiles.Count, community.Count);
        foreach (var (squad, tile) in community.Zip(tiles))
        {
            Assert.Equal((long)tile["squadId"]!, (long)squad["squadId"]!);
            Assert.Equal((string)tile["clubName"]!, (string)squad["squadName"]!);
            Assert.Equal((long)tile["rating"]!, (long)squad["rating"]!);
            Assert.Equal((long)tile["chemistry"]!, (long)squad["chemistry"]!);
        }
        // Only the categories asked for are answered.
        Assert.Empty(Assert.IsType<JsonArray>(rt.Call("GET", "/ut/game/fifa21/houserules/user/squads/offline/lite?categoryNames=FIFA&nations=14")));
    }

    [Fact]
    public void AChosenCommunitySquadIsTheSquadBattlesOpponent()
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        var chosen = rt.CallObject("GET", "/ut/game/fifa21/houserules/user/squads/offline?categoryName=COMMUNITY&squadIds=2");
        var opponent = rt.CallObject("GET", "/ut/game/fifa21/sqbt/user/opponentsquad/2");
        Assert.True(JsonNode.DeepEquals(opponent, chosen));
        Assert.Equal(23, chosen["players"]!.AsArray().Count);
    }

    [Fact]
    public void AChosenTotwSquadIsTheArchivedTeamAndMatchesItsSummary()
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        var totw = rt.Call("GET", List).AsArray().Single(category => (string)category!["category"]! == "TOTW")!;
        var summary = totw["leagues"]![0]!["squads"]!.AsArray()[0]!.AsObject();
        var squadId = (long)summary["squadId"]!;
        var chosen = rt.CallObject("GET", $"/ut/game/fifa21/houserules/user/squads/offline?categoryName=TOTW&squadIds={squadId}");
        var featured = rt.CallObject("GET", $"/ut/game/fifa21/featuredsquad/{squadId}?featureConsumerId=sqbttotw");
        Assert.True(JsonNode.DeepEquals(featured, chosen));
        Assert.Equal((string)chosen["squadName"]!, (string)summary["squadName"]!);
        Assert.Equal((long)chosen["chemistry"]!, (long)summary["chemistry"]!);
        // Newest first, and never past the archive's current week.
        Assert.Equal($"Team of the Week {rt.Game.Rules.Totw.Current}", (string)summary["squadName"]!);
    }

    [Theory]
    [InlineData("categoryName=COMMUNITY&squadIds=99")]
    [InlineData("categoryName=FIFA&squadIds=1")]
    [InlineData("categoryName=TOTW&squadIds=1")]
    [InlineData("categoryName=COMMUNITY&squadIds=x")]
    public void AnUnknownSquadIsNotFound(string query)
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        Assert.Equal(404, rt.CallRaw("GET", "/ut/game/fifa21/houserules/user/squads/offline?" + query).Status);
    }
}
