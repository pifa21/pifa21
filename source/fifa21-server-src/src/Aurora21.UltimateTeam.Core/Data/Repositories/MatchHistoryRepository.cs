using System.Text.Json.Nodes;

namespace Aurora21.UltimateTeam.Core.Data.Repositories;

/// <summary>One scorer of a recorded match: the card (its resource id) and what it did in that match.</summary>
public sealed record MatchScorer(long ResourceId, long Goals, long Assists);

/// <summary>One settled match as the launcher's Overview shows it (migration 189 match_history).</summary>
public sealed record MatchHistoryRow(long ClubId, string ClubName, long PlayedAt, string Mode, string EndReason, int GoalsFor,
    int GoalsAgainst, string Outcome, long? OpponentClubId, string? OpponentName, IReadOnlyList<MatchScorer> Scorers);

/// <summary>A club's own card and its lifetime record for the club (player_items.match_stats, migration 036).</summary>
public sealed record ClubScorerRow(long ClubId, long ResourceId, long Games, long Goals, long Assists);

public static class MatchHistoryRepository
{
    /// <summary>The history's competition name for a settled match's reward mode (null: no competition, a friendly).</summary>
    public static string ModeOf(string? rewardMode) => rewardMode switch
    {
        Rules.RewardModes.Rivals => "rivals",
        Rules.RewardModes.WeekendLeague => "weekend_league",
        Rules.RewardModes.SquadBattles => "squad_battles",
        _ => "friendly",
    };

    /// <summary>
    /// Records the match for this club once (a replayed settlement keeps the first row). The scorers are this club's
    /// cards that FIFA's match end credits with goals or assists, by the card's resource id; the opponent is the club that
    /// plays under <paramref name="opponentPersona"/>, with the name it has now.
    /// </summary>
    public static ValueTask<int> AddMatchHistoryAsync(this IUnitOfWork work, string matchKey, string mode, string endReason,
        long goalsFor, long goalsAgainst, string outcome, long? opponentPersona, IEnumerable<(long NativeItemId, long Goals, long Assists)> scorers) =>
        work.ExecuteAsync("""
            -- query: match-history.add
            INSERT INTO ultimateteam.match_history(club_id, match_key, played_at, mode, end_reason, goals_for, goals_against, outcome,
                opponent_persona, opponent_club_id, opponent_name, scorers)
            SELECT @club, @key, @now, @mode, @reason, @for, @against, @outcome, @persona::bigint, o.id, o.display_name,
                COALESCE((SELECT jsonb_agg(jsonb_build_object('resourceId', d.native_resource_id, 'goals', x.goals, 'assists', x.assists)
                          ORDER BY x.goals DESC, x.assists DESC)
                   FROM json_to_recordset(@scorers) AS x(native_item_id bigint, goals bigint, assists bigint)
                   JOIN ultimateteam.items i ON i.club_id = @club AND i.native_item_id = x.native_item_id AND i.family_id = 1
                   JOIN ultimateteam.item_definitions d ON d.definition_id = i.definition_id
                   WHERE d.native_resource_id IS NOT NULL), '[]'::jsonb)
            FROM (SELECT 1) one
            LEFT JOIN LATERAL (SELECT c.id, c.display_name FROM ultimateteam.clubs c
                               WHERE @persona::bigint IS NOT NULL AND c.persona_id = @persona::bigint AND c.id <> @club ORDER BY c.id LIMIT 1) o ON true
            ON CONFLICT (club_id, match_key) DO NOTHING
            """, ("key", matchKey), ("now", work.NowSeconds), ("mode", mode), ("reason", endReason.Length > 0 ? endReason : "UNSET"),
            ("for", (int)Math.Clamp(goalsFor, 0, int.MaxValue)), ("against", (int)Math.Clamp(goalsAgainst, 0, int.MaxValue)), ("outcome", outcome),
            ("persona", opponentPersona),
            ("scorers", RelationalItemRepository.Rows(scorers.Where(s => s.NativeItemId > 0 && s.Goals + s.Assists > 0)
                .Select(s => new { native_item_id = s.NativeItemId, goals = s.Goals, assists = s.Assists }).ToList())));

    /// <summary>Every recorded match of every club, newest first (at most <paramref name="limit"/>).</summary>
    public static ValueTask<List<MatchHistoryRow>> MatchHistoryAsync(this IUnitOfWork work, int limit) =>
        work.QueryAsync("""
            -- query: match-history.list
            SELECT h.club_id, COALESCE(c.display_name, ''), h.played_at, h.mode, h.end_reason, h.goals_for, h.goals_against, h.outcome,
                   COALESCE(h.opponent_club_id, o.id), COALESCE(o.display_name, h.opponent_name), h.scorers::text
            FROM ultimateteam.match_history h
            JOIN ultimateteam.clubs c ON c.id = h.club_id
            LEFT JOIN ultimateteam.clubs o ON o.id = h.opponent_club_id
            ORDER BY h.played_at DESC, h.id DESC
            LIMIT @limit
            """, r => new MatchHistoryRow(r.GetInt64(0), r.GetString(1), r.GetInt64(2), r.GetString(3), r.GetString(4), r.GetInt32(5),
                r.GetInt32(6), r.GetString(7), r.IsDBNull(8) ? null : r.GetInt64(8), r.IsDBNull(9) ? null : r.GetString(9),
                (JsonNode.Parse(r.GetString(10)) as JsonArray ?? new JsonArray()).OfType<JsonObject>()
                    .Select(s => new MatchScorer(s["resourceId"]?.GetValue<long>() ?? 0, s["goals"]?.GetValue<long>() ?? 0, s["assists"]?.GetValue<long>() ?? 0))
                    .ToList()),
            ("limit", limit));

    /// <summary>The clubs (id and name) that play under an account name.</summary>
    public static ValueTask<List<(long ClubId, string Name)>> NamedClubsAsync(this IUnitOfWork work) =>
        work.QueryAsync("""
            -- query: match-history.clubs
            SELECT id, display_name FROM ultimateteam.clubs WHERE display_name IS NOT NULL AND btrim(display_name) <> '' ORDER BY id
            """, r => (r.GetInt64(0), r.GetString(1)));

    /// <summary>Each club's all-time win/draw/loss record (club_records, every settled match since migration 055).</summary>
    public static ValueTask<List<(long ClubId, long Won, long Draw, long Loss)>> ClubRecordsAsync(this IUnitOfWork work) =>
        work.QueryAsync("""
            -- query: match-history.club-records
            SELECT club_id, won, draw, loss FROM ultimateteam.club_records ORDER BY club_id
            """, r => (r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3)));

    /// <summary>Each club's cards with lifetime goals, most goals first (the club's top scorers, from every mode).</summary>
    public static ValueTask<List<ClubScorerRow>> TopScorersAsync(this IUnitOfWork work, int perClub) =>
        work.QueryAsync("""
            -- query: match-history.top-scorers
            SELECT club_id, resource_id, games, goals, assists FROM (
                SELECT i.club_id, d.native_resource_id AS resource_id,
                       (p.match_stats -> 'lifetime' ->> 0)::bigint AS games, (p.match_stats -> 'lifetime' ->> 1)::bigint AS goals,
                       p.lifetime_assists AS assists,
                       row_number() OVER (PARTITION BY i.club_id ORDER BY (p.match_stats -> 'lifetime' ->> 1)::bigint DESC,
                                          p.lifetime_assists DESC, i.id) AS position
                FROM ultimateteam.player_items p
                JOIN ultimateteam.items i ON i.id = p.item_id AND i.family_id = 1
                JOIN ultimateteam.item_definitions d ON d.definition_id = i.definition_id
                WHERE d.native_resource_id IS NOT NULL AND ((p.match_stats -> 'lifetime' ->> 1)::bigint > 0 OR p.lifetime_assists > 0)
            ) ranked WHERE position <= @per ORDER BY club_id, position
            """, r => new ClubScorerRow(r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4)), ("per", perClub));
}
