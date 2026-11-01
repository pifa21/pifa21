using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Aurora21.UltimateTeam.Core.Data;
using Aurora21.UltimateTeam.Core.Data.Repositories;
using Aurora21.UltimateTeam.Core.Sessions;

namespace Aurora21.UltimateTeam.Server.Access;

/// <summary>
/// Portable clubs (owner, 2026-10-16): <c>POST /antirevival/v1/club</c> <c>{token, account, mode, club?, knownVersion?}</c>.
/// Every player keeps one main club; their launcher carries it between hosts, so an account is the same club whether its
/// player hosts or joins. Only the address that claimed the account (with this host's claim token) may load or save it.
/// <list type="bullet">
/// <item><c>auto</c> (joining or hosting): compares the player's copy with this host's and loads the player's copy, sends
/// this host's copy back, or reports a <c>conflict</c> with both summaries when both changed (or two unrelated copies
/// exist), so the player chooses;</item>
/// <item><c>useMine</c> / <c>useHost</c>: the player's choice after a conflict;</item>
/// <item><c>save</c>: during and after a session, this host's copy for the player to keep.</item>
/// </list>
/// A copy that is replaced is first written to <c>runtime/club-backups</c> on this host (and kept by the player's launcher),
/// never just dropped. The import is one transaction: any failure leaves this host's copy unchanged.
/// </summary>
public static class AntiRevivalClubSync
{
    public static async Task HandleAsync(HttpContext context, byte[] body, PlayerRegistry players, ILogger log)
    {
        async Task Reply(int status, JsonObject value)
        {
            context.Response.StatusCode = status;
            context.Response.ContentType = "application/json";
            context.Response.Headers.CacheControl = "no-store";
            await context.Response.WriteAsync(value.ToJsonString(), context.RequestAborted);
        }
        if (!HttpMethods.IsPost(context.Request.Method))
        {
            await Reply(405, new JsonObject { ["ok"] = false, ["error"] = "post_required" });
            return;
        }
        JsonObject request;
        try { request = JsonNode.Parse(body) as JsonObject ?? throw new FormatException(); }
        catch (Exception error) when (error is System.Text.Json.JsonException or FormatException)
        {
            await Reply(400, new JsonObject { ["ok"] = false, ["error"] = "invalid_json" });
            return;
        }
        var token = request["token"]?.GetValue<string>();
        var account = request["account"]?.GetValue<string>()?.Trim();
        var mode = request["mode"]?.GetValue<string>() ?? "auto";
        var address = PeerAccounts.Normalize(context.Connection.RemoteIpAddress);
        if (!PeerAccounts.TokenMatches(token))
        {
            await Reply(401, new JsonObject { ["ok"] = false, ["error"] = "bad_claim_token" });
            return;
        }
        if (account is null || address is null || !string.Equals(PeerAccounts.AccountFor(address), account, StringComparison.OrdinalIgnoreCase))
        {
            await Reply(403, new JsonObject { ["ok"] = false, ["error"] = "account_not_claimed", ["message"] = "Claim the account from this PC first." });
            return;
        }
        if (mode is not ("auto" or "useMine" or "useHost" or "save"))
        {
            await Reply(400, new JsonObject { ["ok"] = false, ["error"] = "bad_mode" });
            return;
        }
        var mine = request["club"] as JsonObject;
        if (mode == "useMine" && mine is null)
        {
            await Reply(400, new JsonObject { ["ok"] = false, ["error"] = "club_required" });
            return;
        }
        var knownVersion = request["knownVersion"]?.GetValue<string>();
        var backups = Path.Combine(players.Local.Game.Paths.RuntimeRoot, "club-backups");

        using var lease = await players.AcquireAsync(PeerAccounts.IdentityOf(account), context.RequestAborted);
        var game = lease.Session.Game;
        try
        {
            var reply = await game.RunAsync("anti-revival-club-sync", async uow =>
            {
                await uow.LockClubAsync();
                return await DecideAsync(uow, account, mode, mine, knownVersion, backups, log);
            }, context.RequestAborted);
            await Reply(200, reply);
        }
        catch (InvalidDataException error)
        {
            log.LogWarning("CLUB SYNC refused for {Account}: {Error}", account, error.Message);
            await Reply(400, new JsonObject { ["ok"] = false, ["error"] = "invalid_club", ["message"] = error.Message });
        }
        catch (Npgsql.PostgresException error)
        {
            log.LogError(error, "CLUB SYNC import failed for {Account}; this host's copy is unchanged", account);
            await Reply(500, new JsonObject { ["ok"] = false, ["error"] = "import_failed",
                ["message"] = "The club could not be loaded on this host (nothing was changed): " + error.MessageText });
        }
    }

    /// <summary>The sync stamp a portable copy carries: lineage, generation (order) and version (identity of that exact copy).</summary>
    private sealed record Stamp(string Id, long Generation, string Version);

    private static Stamp? StampOf(JsonObject? document) =>
        document?["sync"] is JsonObject sync && sync["id"]?.GetValue<string>() is { Length: > 0 } id
            ? new Stamp(id, ClubTransfer.Number(sync["generation"]) ?? 0, sync["version"]?.GetValue<string>() ?? "") : null;

    private static JsonObject StampJson(Stamp stamp) => new() { ["id"] = stamp.Id, ["generation"] = stamp.Generation, ["version"] = stamp.Version };

    private static string NewId() => Guid.NewGuid().ToString("N");

    /// <summary>
    /// The decision for one request (inside the club's locked transaction). Public for the tests.
    /// <list type="bullet">
    /// <item>Every distinct copy of a club has a version id; equal version ids mean exactly the same copy. The generation
    /// only orders copies of one lineage, so two hosts that both changed a club never mistake it for the same copy.</item>
    /// <item>This host's copy "changed" when its rows differ from the fingerprint taken at its last sync.</item>
    /// </list>
    /// </summary>
    public static async ValueTask<JsonObject> DecideAsync(Core.Data.IUnitOfWork uow, string account, string mode, JsonObject? mine,
        string? knownVersion, string backups, ILogger log)
    {
        var schema = await ClubTransfer.SchemaVersionAsync(uow);
        var host = await ClubTransfer.ExportAsync(uow, account, schema);
        var state = await ClubTransfer.SyncStateAsync(uow);
        var pristine = await uow.IsPristineAsync();
        var mineStamp = StampOf(mine);
        var changed = state is not null && state.Fingerprint != host.Fingerprint;
        var hostStamp = state is null ? null : new Stamp(state.SyncId, state.Generation, state.Version);

        JsonObject Reply(string action, Stamp? stamp, bool withClub, string message, ClubCopySummary summary)
        {
            var reply = new JsonObject
            {
                ["ok"] = true, ["action"] = action, ["message"] = message,
                ["sync"] = stamp is null ? null : StampJson(stamp),
                ["host"] = summary.ToJson(),
            };
            if (withClub && stamp is not null)
            {
                var club = (JsonObject)host.Document.DeepClone();
                club["sync"] = StampJson(stamp);
                reply["club"] = club;
            }
            return reply;
        }
        // This host's copy becomes the player's copy; a changed copy is a new version.
        async ValueTask<JsonObject> SendHost(Stamp stamp, string action, string message)
        {
            await ClubTransfer.SetSyncStateAsync(uow, new ClubTransfer.SyncState(stamp.Id, stamp.Generation, stamp.Version, host.Fingerprint), action);
            return Reply(action, stamp, withClub: true, message, host.Summary);
        }
        Stamp NextVersion(long generation) => new(hostStamp?.Id ?? mineStamp?.Id ?? NewId(), generation, NewId());
        // The player's copy replaces this host's (after a backup); this host now holds exactly that version.
        async ValueTask<JsonObject> Import(Stamp stamp, string reason)
        {
            if (!pristine) Backup(host.Document, account, reason, backups);
            var result = await ClubTransfer.ImportAsync(uow, mine!, schema);
            var after = await ClubTransfer.ExportAsync(uow, account, schema);
            await ClubTransfer.SetSyncStateAsync(uow, new ClubTransfer.SyncState(stamp.Id, stamp.Generation, stamp.Version, after.Fingerprint), "imported");
            log.LogWarning("CLUB SYNC {Account}: loaded the player's copy (generation {Generation}); rows {Rows}; skipped {Skipped}",
                account, stamp.Generation, result.Written.Values.Sum(), string.Join(",", result.Skipped.Select(s => $"{s.Key}={s.Value}")));
            var reply = Reply("imported", stamp, withClub: false, "Your club was loaded on this host.", after.Summary);
            reply["skipped"] = new JsonObject(result.Skipped.Select(s => KeyValuePair.Create(s.Key, (JsonNode?)s.Value)));
            return reply;
        }
        JsonObject Conflict(string why) => new()
        {
            ["ok"] = true, ["action"] = "conflict", ["message"] = why,
            ["host"] = host.Summary.ToJson(),
            ["mine"] = ClubTransfer.Summarize(mine!).ToJson(),
        };

        switch (mode)
        {
            case "useMine":
                // The player's copy stays as it is (same version); a copy without a stamp gets one.
                return await Import(mineStamp ?? new Stamp(NewId(), 1, NewId()), "replaced-by-player-choice");
            case "useHost":
                return await SendHost(new Stamp(hostStamp?.Id ?? NewId(), Math.Max(mineStamp?.Generation ?? 0, hostStamp?.Generation ?? 0) + 1, NewId()),
                    "host-newer", "This host's copy is now your main club.");
            case "save":
            {
                if (pristine && hostStamp is null) return Reply("none", null, withClub: false, "Nothing to save yet.", host.Summary);
                var stamp = hostStamp is null ? new Stamp(NewId(), 1, NewId()) : changed ? NextVersion(hostStamp.Generation + 1) : hostStamp;
                if (hostStamp is null || changed)
                    await ClubTransfer.SetSyncStateAsync(uow, new ClubTransfer.SyncState(stamp.Id, stamp.Generation, stamp.Version, host.Fingerprint), "saved");
                return Reply("saved", stamp, withClub: knownVersion != stamp.Version, "Saved.", host.Summary);
            }
        }

        // auto
        if (mine is null)
        {
            if (pristine) return Reply("none", null, withClub: false, "A new club: it is created when the game starts.", host.Summary);
            if (hostStamp is null) return await SendHost(new Stamp(NewId(), 1, NewId()), "adopted", "This host's copy is now your main club.");
            return await SendHost(changed ? NextVersion(hostStamp.Generation + 1) : hostStamp, "host-newer", "Your club from this host was saved to your PC.");
        }
        if (mineStamp is null) throw new InvalidDataException("The club file has no sync information.");
        if (pristine) return await Import(mineStamp, "new-here");
        if (hostStamp is null) return Conflict("This host has a different club for this account that was never synced.");
        if (hostStamp.Id != mineStamp.Id) return Conflict("This host's club and yours are different copies of this account.");
        if (hostStamp.Version == mineStamp.Version)
            return changed ? await SendHost(NextVersion(hostStamp.Generation + 1), "host-newer", "This host had newer progress; it was saved to your PC.")
                           : Reply("same", hostStamp, withClub: false, "Your club is up to date on this host.", host.Summary);
        if (!changed && mineStamp.Generation > hostStamp.Generation) return await Import(mineStamp, "newer-from-player");
        if (!changed && mineStamp.Generation < hostStamp.Generation)
            return await SendHost(hostStamp, "host-newer", "This host had a newer copy of your club; it was saved to your PC.");
        return Conflict(changed ? "Your club changed on another host and this host's copy changed too."
                                : "This host and your PC hold two different versions of your club.");
    }
    private static void Backup(JsonObject document, string account, string reason, string folder)
    {
        Directory.CreateDirectory(folder);
        var safe = string.Concat(account.Select(c => char.IsLetterOrDigit(c) || c is '_' or '.' or '-' ? c : '_'));
        var path = Path.Combine(folder, $"{safe}-{DateTimeOffset.Now:yyyyMMdd-HHmmss}-{reason}.json");
        File.WriteAllText(path, document.ToJsonString());
    }
}
