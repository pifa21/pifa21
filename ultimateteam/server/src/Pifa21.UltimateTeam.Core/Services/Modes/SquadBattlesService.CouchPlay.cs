using System.Text.Json.Nodes;
using Pifa21.UltimateTeam.Core.Data;
using Pifa21.UltimateTeam.Core.Helpers.Json;
using Pifa21.UltimateTeam.Core.Models;
using Pifa21.UltimateTeam.Core.Rules;

namespace Pifa21.UltimateTeam.Core.Services.Modes;

/// <summary>
/// FUT Friendlies Couch Play's opponent squads (offline House Rules), decoded from CardsDLL (couch-play-contract.md):
/// the squad list FIFA asks for with <c>houserules/user/squads/offline/lite</c> and the one squad it then loads with
/// <c>houserules/user/squads/offline</c>. Community squads are this week's Squad Battles set (other real clubs on the
/// server, generated squads filling in) and TOTW squads the archived Teams of the Week up to the current one, so the
/// chosen squad is the document Squad Battles already serves. FIFA (real club) squads are not offered.
/// </summary>
public sealed partial class SquadBattlesService
{
    public const string CommunityCategory = "COMMUNITY";
    public const string TotwCategory = "TOTW";

    /// <summary>
    /// The squad list (FutGetHouseRulesPartialSquadsServerResponse, CardsDLL 0x34fcb0): a bare array of categories, each
    /// with the first requested nation and one league of squad summaries. Community squads repeat the Squad Battles hub's
    /// tiles (the week's set is drawn here when it has not been yet). attRating, midRating and defRating repeat the rating.
    /// </summary>
    public async ValueTask<JsonArray> CouchSquadListAsync(IUnitOfWork uow, IReadOnlyCollection<string> categories, long nationId)
    {
        var list = new JsonArray();
        if (categories.Contains(CommunityCategory))
        {
            var set = await CurrentSetAsync(uow, CurrentWeek);
            var squads = set.Squads.OfType<JsonObject>().Select(squad => Summary(squad)).Select(tile => CouchSummary(tile.Int("squadId"),
                Clip(tile.Str("clubName"), 32), Clip(tile.Str("clubAbbr"), 4), tile.Int("rating"), tile.Int("chemistry"), tile.Int("badgeAssetId"),
                tile.Int("estDate"))).ToList();
            list.Add(CouchCategory(CommunityCategory, nationId, squads));
        }
        if (categories.Contains(TotwCategory) && Game.Rules.Totw.Current > 0)
        {
            var squads = Game.Rules.Totw.Weeks.Where(entry => entry.Week <= Game.Rules.Totw.Current).OrderByDescending(entry => entry.Week)
                .Select(entry => CouchSummary(Totw.SquadId(entry.Week), $"Team of the Week {entry.Week}", TotwCategory,
                    (long)Math.Round(entry.Starters.Average(card => card.Rating), MidpointRounding.ToEven), TotwChemistry(entry),
                    Totw.Crest, Rules.HomeAway.EstDateBase));
            list.Add(CouchCategory(TotwCategory, nationId, squads));
        }
        return list;
    }

    /// <summary>
    /// The chosen squad (FutGetOfflineSquadServerResponse, CardsDLL 0x2c2900): in offline House Rules (FE mode 1007) a bare
    /// squad object, read by the same squad parser as the Squad Battles opponent squad.
    /// </summary>
    public async ValueTask<FutResult> CouchSquadAsync(IUnitOfWork uow, string category, long squadId)
    {
        if (category == CommunityCategory && (await CurrentSetAsync(uow, CurrentWeek)).Squads.OfType<JsonObject>().Any(squad => Present(squad, "id", -1) == squadId))
        {
            return FutResult.Ok(await SetDocumentAsync(uow, squadId));
        }
        if (category == TotwCategory && Totw.WeekOf(squadId) is { } week && week <= Game.Rules.Totw.Current
            && await TotwDocumentAsync(uow, week) is { } document)
        {
            return FutResult.Ok(document);
        }
        return FutResult.Error(404, "no such squad");
    }

    /// <summary>CardsDLL copies squadName into 33 bytes and clubAbbr into 5 (0x3365d0).</summary>
    private static string Clip(string? text, int length) => text is null ? string.Empty : text.Length <= length ? text : text[..length];

    private static JsonObject CouchCategory(string category, long nationId, IEnumerable<JsonObject> squads) =>
        TemplateLibrary.Core.Object("friendlies/couch-squad-category", new TemplateArgs
        {
            ["category"] = category,
            ["nationId"] = nationId,
            ["leagues"] = new JsonArray(TemplateLibrary.Core.Object("friendlies/couch-squad-league", new TemplateArgs
            {
                ["leagueId"] = 0,
                ["squads"] = new JsonArray(squads.Select(squad => (JsonNode?)squad).ToArray()),
            })),
        });

    private static JsonObject CouchSummary(long squadId, string name, string abbr, long rating, long chemistry, long badge, long estDate) =>
        TemplateLibrary.Core.Object("friendlies/couch-squad-summary", new TemplateArgs
        {
            ["squadId"] = squadId,
            ["squadName"] = name,
            ["clubAbbr"] = abbr,
            ["rating"] = rating,
            ["attRating"] = rating,
            ["midRating"] = rating,
            ["defRating"] = rating,
            ["chemistry"] = chemistry,
            ["badgeId"] = badge,
            ["estDate"] = estDate,
        });

    /// <summary>The archived XI's chemistry in its formation slots, as the TOTW squad document reports it.</summary>
    private long TotwChemistry(TotwWeek entry)
    {
        if (TotwStarters(entry) is not { } starters)
        {
            return 0;
        }
        var items = starters.Select((card, index) => TotwSlot(entry.Week, index, card)["itemData"]!.AsObject()).ToList();
        return Game.Chemistry.SquadChemistry(entry.Formation, items, null) ?? 0;
    }
}
