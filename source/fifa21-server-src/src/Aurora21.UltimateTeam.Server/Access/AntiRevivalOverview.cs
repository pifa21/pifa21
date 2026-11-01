using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Aurora21.UltimateTeam.Core.Data.Repositories;
using Aurora21.UltimateTeam.Core.Sessions;

namespace Aurora21.UltimateTeam.Server.Access;

/// <summary>
/// Anti Revival <c>GET /antirevival/v1/overview</c> (header <c>X-AntiRevival-Token</c>: the host's account-claim token,
/// which only launchers holding this host's code have): the launcher's Overview, read-only, from this host's database.
/// <list type="bullet">
/// <item><c>accounts</c>: each named club with its all-time record (club_records), the totals of its recorded matches
/// (match_history, migration 189) and its top scorers (each card's lifetime goals for the club).</item>
/// <item><c>matches</c>: the recorded matches, newest first, each from its own club's side, with the competition
/// (rivals, weekend_league = FUT Champions, squad_battles, friendly), the score, the result, the opponent and the scorers.</item>
/// </list>
/// Only stored results are reported; a match the server never recorded is not invented. <c>historySince</c> is when the
/// first recorded match was played (null: none yet).
/// </summary>
public static class AntiRevivalOverview
{
    public const string TokenHeader = "X-AntiRevival-Token";
    private const int MatchLimit = 500;
    private const int ScorersPerClub = 5;

    public static async Task HandleAsync(HttpContext context, PlayerRegistry players, ILogger log)
    {
        async Task Reply(int status, JsonNode value)
        {
            context.Response.StatusCode = status;
            context.Response.ContentType = "application/json";
            context.Response.Headers.CacheControl = "no-store";
            await context.Response.WriteAsync(value.ToJsonString(), context.RequestAborted);
        }
        if (!HttpMethods.IsGet(context.Request.Method))
        {
            await Reply(405, new JsonObject { ["ok"] = false, ["error"] = "get_required" });
            return;
        }
        var token = context.Request.Headers.TryGetValue(TokenHeader, out var value) ? value.ToString() : null;
        if (!PeerAccounts.TokenMatches(token))
        {
            log.LogWarning("ANTI-REVIVAL OVERVIEW refused from {Peer}: bad token", context.Connection.RemoteIpAddress);
            await Reply(401, new JsonObject { ["ok"] = false, ["error"] = "bad_claim_token" });
            return;
        }
        var game = players.Local.Game;
        var (clubs, records, matches, scorers) = await game.ReadAsync(async uow =>
            (await uow.NamedClubsAsync(), await uow.ClubRecordsAsync(), await uow.MatchHistoryAsync(MatchLimit), await uow.TopScorersAsync(ScorersPerClub)),
            context.RequestAborted);
        await Reply(200, Build(game.Players.Find, clubs, records, matches, scorers, DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
    }

    /// <summary>The Overview document (separate from the HTTP handling so it can be tested on its own).</summary>
    public static JsonObject Build(Func<long, Core.Catalog.PlayerMeta?> findCard, IReadOnlyList<(long ClubId, string Name)> clubs,
        IReadOnlyList<(long ClubId, long Won, long Draw, long Loss)> records, IReadOnlyList<MatchHistoryRow> matches,
        IReadOnlyList<ClubScorerRow> scorers, long now)
    {
        JsonObject Card(long resourceId)
        {
            var card = findCard(resourceId);
            var common = card?.Str("commonName") ?? "";
            return new JsonObject
            {
                ["resourceId"] = resourceId,
                ["name"] = common.Length > 0 ? common : card?.Str("name") is { Length: > 0 } name ? name : $"Card {resourceId}",
                ["rating"] = card?.Rating,
            };
        }
        var named = clubs.ToDictionary(club => club.ClubId, club => club.Name);
        var accounts = new JsonArray();
        foreach (var (clubId, name) in clubs)
        {
            var own = matches.Where(match => match.ClubId == clubId).ToList();
            JsonObject Totals(IEnumerable<MatchHistoryRow> rows)
            {
                var list = rows.ToList();
                return new JsonObject
                {
                    ["played"] = list.Count,
                    ["won"] = list.Count(row => row.Outcome == "win"),
                    ["draw"] = list.Count(row => row.Outcome == "draw"),
                    ["loss"] = list.Count(row => row.Outcome == "loss"),
                    ["goalsFor"] = list.Sum(row => row.GoalsFor),
                    ["goalsAgainst"] = list.Sum(row => row.GoalsAgainst),
                };
            }
            var byMode = new JsonObject();
            foreach (var mode in own.Select(row => row.Mode).Distinct().Order(StringComparer.Ordinal))
                byMode[mode] = Totals(own.Where(row => row.Mode == mode));
            var record = records.FirstOrDefault(row => row.ClubId == clubId);
            accounts.Add(new JsonObject
            {
                ["clubId"] = clubId,
                ["name"] = name,
                ["record"] = new JsonObject { ["won"] = record.Won, ["draw"] = record.Draw, ["loss"] = record.Loss },
                ["history"] = Totals(own),
                ["byMode"] = byMode,
                ["topScorers"] = new JsonArray(scorers.Where(row => row.ClubId == clubId).Select(row =>
                {
                    var card = Card(row.ResourceId);
                    card["games"] = row.Games;
                    card["goals"] = row.Goals;
                    card["assists"] = row.Assists;
                    return (JsonNode?)card;
                }).ToArray()),
            });
        }
        var list = new JsonArray(matches.Select(match => (JsonNode?)new JsonObject
        {
            ["clubId"] = match.ClubId,
            ["club"] = match.ClubName,
            ["playedAt"] = match.PlayedAt,
            ["mode"] = match.Mode,
            ["endReason"] = match.EndReason,
            ["goalsFor"] = match.GoalsFor,
            ["goalsAgainst"] = match.GoalsAgainst,
            ["outcome"] = match.Outcome,
            ["opponentClubId"] = match.OpponentClubId,
            ["opponent"] = match.OpponentName ?? (match.OpponentClubId is { } id && named.TryGetValue(id, out var opponent) ? opponent : null),
            ["scorers"] = new JsonArray(match.Scorers.Select(scorer =>
            {
                var card = Card(scorer.ResourceId);
                card["goals"] = scorer.Goals;
                card["assists"] = scorer.Assists;
                return (JsonNode?)card;
            }).ToArray()),
        }).ToArray());
        return new JsonObject
        {
            ["ok"] = true,
            ["generatedAt"] = now,
            ["historySince"] = matches.Count == 0 ? null : matches.Min(match => match.PlayedAt),
            ["accounts"] = accounts,
            ["matches"] = list,
        };
    }
}
