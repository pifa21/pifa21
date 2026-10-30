using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Primitives;

namespace Pifa21.SelfHost.Signer;

/// <summary>
/// The operator's player list behind the signer's admin page (<c>/admin/</c> on its own loopback listener, reached through
/// an SSH tunnel like the server's panel and never published through the proxy). Being able to reach the port is the
/// credential, so <see cref="Refusal"/> also stops a web page in the operator's browser from using it: only the admin
/// port, a loopback peer, a loopback Host (no DNS rebinding), no cross-site fetch and, for changes, a JSON body.
/// </summary>
public sealed class AdminApi(PlayerKeyStore players, SessionStore sessions, SignerOptions options)
{
    /// <summary>Why this request may not use the admin page, or null when it may.</summary>
    public static (int Status, string Error)? Refusal(HttpContext context, int adminPort)
    {
        if (context.Connection.LocalPort != adminPort) return (404, "not_found");
        if (context.Connection.RemoteIpAddress is not { } peer || !IPAddress.IsLoopback(peer)) return (403, "loopback_only");
        var host = context.Request.Host;
        if (host.Port != adminPort || host.Host is not ("127.0.0.1" or "localhost" or "[::1]")) return (403, "loopback_host_only");
        var site = context.Request.Headers["Sec-Fetch-Site"].ToString();
        if (site is "cross-site" or "same-site") return (403, "cross_site");
        var origin = context.Request.Headers.Origin.ToString();
        if (origin.Length > 0 && origin != $"http://{host}") return (403, "cross_origin");
        if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method) &&
            context.Request.ContentType?.StartsWith("application/json", StringComparison.OrdinalIgnoreCase) != true)
            return (415, "json_required");
        return null;
    }

    public object State()
    {
        var now = DateTimeOffset.UtcNow;
        var active = sessions.Load().Where(session => session.Expires > now).GroupBy(session => session.DiscordId)
            .ToDictionary(group => group.Key, group => (Count: group.Count(), Last: group.Max(session => session.Created)));
        return new
        {
            issuer = options.Issuer,
            discord = options.Discord is { } discord
                ? new { enabled = true, access = (string?)(discord.AnyAccount ? "any" : "listed"), redirect = (string?)(discord.PublicUrl.TrimEnd('/') + "/v1/discord/callback"), sessionDays = discord.SessionDays }
                : new { enabled = false, access = (string?)null, redirect = (string?)null, sessionDays = 0 },
            players = players.Load().OrderBy(player => player.Name ?? player.DiscordId, StringComparer.OrdinalIgnoreCase).Select(player => new
            {
                discordId = player.DiscordId,
                name = player.Name,
                added = player.Added,
                sessions = active.TryGetValue(player.DiscordId, out var mine) ? mine.Count : 0,
                lastSignIn = active.TryGetValue(player.DiscordId, out var last) ? last.Last : (DateTimeOffset?)null,
            }),
            // Discord-signed-in accounts that are not on the list (possible in "any" mode).
            others = active.Keys.Where(id => players.Load().All(player => player.DiscordId != id)).Select(id => new
            {
                discordId = id,
                name = sessions.Load().Where(session => session.DiscordId == id).Select(session => session.Name).LastOrDefault(name => name is not null),
                sessions = active[id].Count,
                lastSignIn = active[id].Last,
            }),
        };
    }

    /// <summary>{discordId, name?, withKey}: adds a player; the key (when asked for) is in the reply once and never again.</summary>
    public (int, object) Add(JsonElement body)
    {
        var id = Text(body, "discordId")?.Trim();
        if (!PlayerKeyStore.IsDiscordId(id)) return (400, Error("The Discord id is 5 to 32 digits (Discord: right-click the user, Copy User ID)."));
        var key = players.Add(id!, Text(body, "name"));
        var withKey = body.TryGetProperty("withKey", out var flag) && flag.ValueKind == JsonValueKind.True;
        return (200, new { ok = true, discordId = id, key = withKey ? key : null });
    }

    public (int, object) Rename(string id, JsonElement body)
    {
        players.Rename(id, Text(body, "name"));
        return (200, new { ok = true });
    }

    public (int, object) NewKey(string id) => (200, new { ok = true, discordId = id, key = players.ReplaceKey(id) });

    public (int, object) SignOut(string id) => (200, new { ok = true, ended = sessions.Revoke(id) });

    public (int, object) Remove(string id)
    {
        var removed = players.Remove(id);
        var ended = sessions.Revoke(id);
        return removed || ended > 0 ? (200, new { ok = true, ended }) : (404, Error($"No player {id}."));
    }

    /// <summary>Runs one change, turning the stores' refusals into replies the page shows.</summary>
    public static (int, object) Guard(Func<(int, object)> change)
    {
        try { return change(); }
        catch (KeyNotFoundException error) { return (404, Error(error.Message)); }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException) { return (400, Error(error.Message)); }
        catch (Exception error) when (error is InvalidDataException or IOException or JsonException) { return (503, Error($"The player files could not be read or written: {error.Message}")); }
    }

    public static object Error(string message) => new { ok = false, error = message };

    private static string? Text(JsonElement body, string name) =>
        body.ValueKind == JsonValueKind.Object && body.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>Headers for every admin reply: never framed, never cached, scripts only from this page.</summary>
    public static void Harden(HttpResponse response)
    {
        response.Headers.CacheControl = "no-store";
        response.Headers.XFrameOptions = "DENY";
        response.Headers.XContentTypeOptions = "nosniff";
        response.Headers["Referrer-Policy"] = "no-referrer";
        response.Headers.ContentSecurityPolicy = new StringValues(
            "default-src 'none'; script-src 'self'; style-src 'self'; connect-src 'self'; img-src 'self' data:; base-uri 'none'; form-action 'none'; frame-ancestors 'none'");
    }
}
