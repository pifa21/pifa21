using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Aurora21.UltimateTeam.Core.Data.Repositories;

namespace Aurora21.UltimateTeam.Server.Panel;

/// <summary>
/// Anti Revival additions to the operator panel (2026-10-15):
/// <list type="bullet">
/// <item>Administrator sign-in (<see cref="PanelAdmins"/>): with <c>--panel-admins</c> every API call needs a signed-in
/// administrator and only the admin role may change anything.</item>
/// <item>The audit log: every change (any non-GET call, allowed or refused) and every sign-in, sign-out and failed sign-in
/// is appended to <c>logs/panel-audit.jsonl</c> with the time, administrator, address, route, result and the request
/// (passwords and tokens removed). <c>GET audit</c> reads it back, newest first.</item>
/// <item>Matches: <c>GET matches</c> lists the recorded match history (migration 189) with filters and per-account totals;
/// <c>DELETE matches/{id}</c> removes one wrongly recorded row (only that history row: no coins, record or progress).</item>
/// </list>
/// </summary>
public sealed partial class OperatorPanel
{
    private static readonly object AuditGate = new();
    private const string AdminItem = "panel-admin";
    internal const string OwnerRemoteItem = "panel-owner-remote";

    private string AuditPath => Path.Combine(options.LogsDirectory ?? AppContext.BaseDirectory, "panel-audit.jsonl");

    /// <summary>The signed-in administrator of this request (null on a panel without administrator accounts).</summary>
    private static PanelSession? AdminOf(HttpContext context) => context.Items.TryGetValue(AdminItem, out var value) ? value as PanelSession : null;

    private static string? CookieToken(HttpContext context) =>
        context.Request.Cookies.TryGetValue(PanelAdmins.CookieName, out var token) ? token : null;

    /// <summary>Appends one audit record. Never throws: a full disk must not turn an applied change into an error.</summary>
    private void Audit(HttpContext context, string action, int status, string? detail = null, JsonElement body = default, string? admin = null)
    {
        try
        {
            var record = new JsonObject
            {
                ["at"] = DateTimeOffset.UtcNow.ToString("O"),
                ["admin"] = admin ?? AdminOf(context)?.Name ?? (options.Admins is null ? "loopback" : null),
                ["role"] = AdminOf(context) is { } session ? PanelAdmins.RoleName(session.Role) : null,
                ["remote"] = context.Connection.RemoteIpAddress?.ToString(),
                ["action"] = action,
                ["status"] = status,
                ["detail"] = detail,
                ["request"] = body.ValueKind is JsonValueKind.Object or JsonValueKind.Array ? Redacted(JsonNode.Parse(body.GetRawText())) : null,
            };
            var line = record.ToJsonString();
            if (line.Length > 8000) { record["request"] = "(too large to log)"; line = record.ToJsonString(); }
            lock (AuditGate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(AuditPath)!);
                File.AppendAllText(AuditPath, line + "\n");
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            _log.LogError("PANEL AUDIT could not be written: {Error}", error.Message);
        }
    }

    /// <summary>A copy of a request body without secrets (password, token, secret fields) or uploaded pictures.</summary>
    private static JsonNode? Redacted(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                var copy = new JsonObject();
                foreach (var (key, value) in obj)
                {
                    var lower = key.ToLowerInvariant();
                    copy[key] = lower.Contains("password") || lower.Contains("token") || lower.Contains("secret") ? "(hidden)"
                        : value is JsonValue text && text.TryGetValue(out string? s) && s.Length > 300 ? $"({s.Length} characters)"
                        : Redacted(value?.DeepClone());
                }
                return copy;
            case JsonArray array:
                return new JsonArray(array.Select(item => Redacted(item?.DeepClone())).ToArray());
            default:
                return node?.DeepClone();
        }
    }

    /// <summary>
    /// The administrator sign-in routes. Returns true when the request was answered here (login, logout, session, or a
    /// refusal); false lets the API route run, with the administrator stored on the request.
    /// </summary>
    private async Task<bool> AdminGateAsync(HttpContext context, string method, string api)
    {
        // The owner's signed remote request (set only by OwnerRemoteAdmin, never by a client): already verified.
        if (context.Items.TryGetValue(OwnerRemoteItem, out var remote) && remote is PanelSession owner)
        {
            context.Items[AdminItem] = owner;
            return false;
        }
        var admins = options.Admins;
        if (admins is null) return false;
        var now = DateTimeOffset.UtcNow;
        if (method == "POST" && api == "login")
        {
            var body = await BodyAsync(context, 4096);
            string? Field(string name) => body.ValueKind == JsonValueKind.Object && body.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            var name = Field("name") ?? Field("username");
            var result = admins.SignIn(name, Field("password"), now);
            if (result.Session is null)
            {
                Audit(context, "sign-in failed", result.RetryAfterSeconds > 0 ? 429 : 401, result.Error, admin: name);
                _log.LogWarning("PANEL sign-in refused for {Name} from {Remote}", name, context.Connection.RemoteIpAddress);
                await Json(context, result.RetryAfterSeconds > 0 ? 429 : 401, new { error = result.Error, mode = "password", configured = admins.HasAccounts });
                return true;
            }
            context.Response.Headers.SetCookie = $"{PanelAdmins.CookieName}={result.Token}; Path=/panel; HttpOnly; SameSite=Strict; Max-Age={12 * 3600}";
            context.Items[AdminItem] = result.Session;
            Audit(context, "sign-in", 200);
            _log.LogInformation("PANEL sign-in {Name} ({Role}) from {Remote}", result.Session.Name, result.Session.Role, context.Connection.RemoteIpAddress);
            await Json(context, 200, new { ok = true, mode = "password", name = result.Session.Name, role = PanelAdmins.RoleName(result.Session.Role) });
            return true;
        }
        var session = admins.Find(CookieToken(context), now);
        if (method == "POST" && api == "logout")
        {
            if (session is not null) { context.Items[AdminItem] = session; Audit(context, "sign-out", 200); }
            admins.SignOut(CookieToken(context));
            context.Response.Headers.SetCookie = $"{PanelAdmins.CookieName}=; Path=/panel; HttpOnly; SameSite=Strict; Max-Age=0";
            await Json(context, 200, new { ok = true, mode = "password" });
            return true;
        }
        if (api == "session")
        {
            if (session is null) await Json(context, 401, new { ok = false, mode = "password", configured = admins.HasAccounts });
            else await Json(context, 200, new { ok = true, mode = "password", name = session.Name, role = PanelAdmins.RoleName(session.Role) });
            return true;
        }
        if (session is null)
        {
            await Json(context, 401, new { error = "Sign in first.", mode = "password" });
            return true;
        }
        context.Items[AdminItem] = session;
        if (method is not ("GET" or "HEAD") && session.Role != PanelRole.Admin)
        {
            Audit(context, $"{method} /panel/api/{api}", 403, "refused: viewer role");
            await Json(context, 403, new { error = "Your administrator account can only view (viewer role). Ask an admin to make the change." });
            return true;
        }
        return false;
    }

    // ------------------------------------------------------------------ GET audit

    private Task<(int, object)?> AuditAsync(ApiRequest request)
    {
        if (request.Method != "GET" || request.Parts.Length != 1) throw new PanelError(405, "method not allowed");
        var limit = QueryInt(request, "limit", 200, 1, 2000);
        var query = request.Query("q").Trim();
        var lines = new List<string>();
        lock (AuditGate)
        {
            if (File.Exists(AuditPath)) lines = File.ReadAllLines(AuditPath).ToList();
        }
        var rows = new List<JsonNode>();
        for (var index = lines.Count - 1; index >= 0 && rows.Count < limit; index--)
        {
            if (lines[index].Length == 0) continue;
            if (query.Length > 0 && !lines[index].Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
            try { if (JsonNode.Parse(lines[index]) is { } row) rows.Add(row); }
            catch (JsonException) { }
        }
        return Task.FromResult<(int, object)?>((200, new { total = lines.Count, file = AuditPath, rows }));
    }

    // ------------------------------------------------------------------ matches

    private async Task<(int, object)?> MatchesAsync(ApiRequest request)
    {
        if (request.Parts is ["matches", var idText] && request.Method == "DELETE")
        {
            if (!long.TryParse(idText, out var id)) throw new PanelError(400, "Match id must be a number.");
            var removed = await game.UnitOfWork.RunAsync(0, "panel-match-history-delete", work => work.ExecuteAsync(
                "DELETE FROM ultimateteam.match_history WHERE id = @id", ("id", id)));
            if (removed == 0) throw new PanelError(404, "That match record does not exist (it may already be removed).");
            _log.LogWarning("PANEL MATCH HISTORY row {Id} removed by {Admin}", id, AdminOf(request.Context)?.Name ?? "loopback");
            return (200, new { ok = true, removed });
        }
        if (request.Method != "GET" || request.Parts.Length != 1) throw new PanelError(405, "method not allowed");
        var limit = QueryInt(request, "limit", 50, 1, 500);
        var offset = QueryInt(request, "offset", 0, 0, 1_000_000);
        string? Filter(string key) => request.Query(key).Trim() is { Length: > 0 } value ? value : null;
        var account = Filter("account");
        var mode = Filter("mode");
        if (mode is not null && mode is not ("rivals" or "weekend_league" or "squad_battles" or "friendly"))
            throw new PanelError(400, "mode must be rivals, weekend_league, squad_battles or friendly.");
        var outcome = Filter("outcome");
        if (outcome is not null && outcome is not ("win" or "draw" or "loss")) throw new PanelError(400, "outcome must be win, draw or loss.");
        var search = Filter("q");
        var (rows, totals) = await game.UnitOfWork.RunReadAsync(0, async work =>
        {
            var rows = await work.QueryAsync("""
                -- query: panel.match-history
                SELECT h.id, h.club_id, COALESCE(c.display_name, ''), c.persona_id, h.played_at, h.mode, h.end_reason, h.goals_for, h.goals_against,
                       h.outcome, COALESCE(o.display_name, h.opponent_name), h.opponent_club_id, h.scorers::text, count(*) OVER ()
                FROM ultimateteam.match_history h
                JOIN ultimateteam.clubs c ON c.id = h.club_id
                LEFT JOIN ultimateteam.clubs o ON o.id = h.opponent_club_id
                WHERE (@account::text IS NULL OR c.display_name ILIKE @account::text)
                  AND (@mode::text IS NULL OR h.mode = @mode::text)
                  AND (@outcome::text IS NULL OR h.outcome = @outcome::text)
                  AND (@q::text IS NULL OR c.display_name ILIKE '%' || @q::text || '%' OR COALESCE(o.display_name, h.opponent_name) ILIKE '%' || @q::text || '%')
                ORDER BY h.played_at DESC, h.id DESC
                OFFSET @offset LIMIT @limit
                """, row => (Id: row.GetInt64(0), ClubId: row.GetInt64(1), Club: row.GetString(2), Persona: row.IsDBNull(3) ? (long?)null : row.GetInt64(3),
                    At: row.GetInt64(4), Mode: row.GetString(5), Reason: row.GetString(6), For: row.GetInt32(7), Against: row.GetInt32(8),
                    Outcome: row.GetString(9), Opponent: row.IsDBNull(10) ? null : row.GetString(10), OpponentClub: row.IsDBNull(11) ? (long?)null : row.GetInt64(11),
                    Scorers: row.GetString(12), Total: row.GetInt64(13)),
                ("account", account), ("mode", mode), ("outcome", outcome), ("q", search), ("offset", offset), ("limit", limit));
            var totals = await work.QueryAsync("""
                -- query: panel.match-history-totals
                SELECT c.display_name, h.mode, count(*), count(*) FILTER (WHERE h.outcome = 'win'), count(*) FILTER (WHERE h.outcome = 'draw'),
                       count(*) FILTER (WHERE h.outcome = 'loss'), COALESCE(sum(h.goals_for), 0), COALESCE(sum(h.goals_against), 0)
                FROM ultimateteam.match_history h JOIN ultimateteam.clubs c ON c.id = h.club_id
                GROUP BY c.display_name, h.mode ORDER BY c.display_name, h.mode
                """, row => (Account: row.IsDBNull(0) ? "" : row.GetString(0), Mode: row.GetString(1), Played: row.GetInt64(2), Won: row.GetInt64(3),
                    Drawn: row.GetInt64(4), Lost: row.GetInt64(5), For: row.GetInt64(6), Against: row.GetInt64(7)));
            return (rows, totals);
        }, request.Aborted);
        string CardName(long resourceId)
        {
            var card = game.Players.Find(resourceId);
            var common = card?.Str("commonName") ?? "";
            return common.Length > 0 ? common : card?.Str("name") is { Length: > 0 } name ? name : $"Card {resourceId}";
        }
        return (200, new
        {
            total = rows.Count > 0 ? rows[0].Total : 0,
            offset,
            limit,
            rows = rows.Select(row => new
            {
                id = row.Id, clubId = row.ClubId, account = row.Club, personaId = row.Persona, playedAt = IsoSeconds(row.At), mode = row.Mode,
                endReason = row.Reason, goalsFor = row.For, goalsAgainst = row.Against, outcome = row.Outcome, opponent = row.Opponent,
                opponentClubId = row.OpponentClub,
                scorers = (JsonNode.Parse(row.Scorers) as JsonArray ?? []).OfType<JsonObject>().Select(scorer => new
                {
                    resourceId = scorer["resourceId"]?.GetValue<long>() ?? 0,
                    name = CardName(scorer["resourceId"]?.GetValue<long>() ?? 0),
                    goals = scorer["goals"]?.GetValue<long>() ?? 0,
                    assists = scorer["assists"]?.GetValue<long>() ?? 0,
                }),
            }),
            totals = totals.Select(row => new
            {
                account = row.Account, mode = row.Mode, played = row.Played, won = row.Won, drawn = row.Drawn, lost = row.Lost,
                goalsFor = row.For, goalsAgainst = row.Against,
            }),
        });
    }
}
