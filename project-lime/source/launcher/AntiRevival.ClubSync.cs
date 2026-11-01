using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AntiRevival.Launcher;

/// <summary>The two copies of an account's club, for the player to choose which one stays their main club.</summary>
internal sealed record ClubConflict(string Account, string HostLabel, JsonObject Host, JsonObject Mine, string Message, DateTimeOffset? MineSavedAt);

internal enum ClubChoice { Mine, Host, Cancel }

/// <summary>
/// Portable clubs (3.0.2): every player has one main club per account, kept on their own PC in
/// FIFA21Online\clubs\&lt;account&gt;.club.json and carried to whichever host they play on, so an account is the same club
/// whether its player hosts or joins.
/// <list type="bullet">
/// <item>Right after the account is claimed (before FIFA 21 starts), <see cref="SyncClubStepAsync"/> sends the saved club to
/// the host (<c>POST /antirevival/v1/club</c>): the host loads it, sends its newer copy back, or reports that both copies
/// changed; then the player picks the main club in a window showing both (<see cref="ClubConflictResolver"/>).</item>
/// <item>While playing, the club is saved back to this PC every minute and once more when the session stops.</item>
/// <item>A copy that is replaced is kept: on this PC in clubs\backups (or as &lt;account&gt;.club.previous.json for routine
/// saves), and on the host in runtime\club-backups.</item>
/// </list>
/// </summary>
internal sealed partial class Fifa21OnlineManager
{
    public string ClubsFolder => Path.Combine(DataRoot, "clubs");
    private string ClubFile(string account) => Path.Combine(ClubsFolder, account.ToLowerInvariant() + ".club.json");

    /// <summary>Asks the player which copy to keep when the host's copy and theirs both changed (set by the main window).</summary>
    public Func<ClubConflict, Task<ClubChoice>>? ClubConflictResolver { get; set; }

    private (string Address, string Token, string Account, IPAddress? Source)? clubEndpoint;
    private System.Threading.Timer? clubTimer;
    private readonly SemaphoreSlim clubSaveGate = new(1, 1);

    private sealed class ClubSyncUnsupportedException() : Exception("This host's server has no club sync.");

    public JsonObject? LoadClubFile(string account)
    {
        try { return File.Exists(ClubFile(account)) ? JsonNode.Parse(File.ReadAllText(ClubFile(account))) as JsonObject : null; }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
        {
            Log($"Club file of '{account}' could not be read ({error.Message}); it is left in place and not used.");
            return null;
        }
    }

    /// <summary>Writes the account's club file (atomically), keeping the previous file as a backup.</summary>
    private void SaveClubFile(string account, JsonObject document, string reason, bool keepBackup)
    {
        Directory.CreateDirectory(ClubsFolder);
        string path = ClubFile(account);
        if (File.Exists(path))
        {
            if (keepBackup)
            {
                string backups = Path.Combine(ClubsFolder, "backups");
                Directory.CreateDirectory(backups);
                File.Copy(path, Path.Combine(backups, $"{account.ToLowerInvariant()}-{DateTimeOffset.Now:yyyyMMdd-HHmmss}-{reason}.club.json"), overwrite: true);
            }
            else File.Copy(path, Path.Combine(ClubsFolder, account.ToLowerInvariant() + ".club.previous.json"), overwrite: true);
        }
        document["savedAt"] = DateTimeOffset.Now.ToString("O");
        string temporary = path + ".tmp";
        File.WriteAllText(temporary, document.ToJsonString());
        File.Move(temporary, path, overwrite: true);
    }

    private void UpdateClubFileSync(string account, JsonNode? sync)
    {
        if (LoadClubFile(account) is not { } document || sync is null) return;
        document["sync"] = sync.DeepClone();
        SaveClubFile(account, document, "sync", keepBackup: false);
    }

    private async Task<JsonObject> PostClubAsync(string address, IPAddress? source, JsonObject body)
    {
        using HttpClient http = SourceBoundHttp(source, TimeSpan.FromMinutes(3));
        using var content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await http.PostAsync($"http://{address}:{VpsEdition.Fifa21Port(8090)}/antirevival/v1/club", content);
        string text = await response.Content.ReadAsStringAsync();
        JsonObject? reply = null;
        try { reply = JsonNode.Parse(text) as JsonObject; } catch (JsonException) { }
        // A server from before 3.0.2 does not know the route (404, or FUT's catch-all answer without an action).
        if (response.StatusCode == HttpStatusCode.NotFound || (response.IsSuccessStatusCode && reply?["action"] is null)) throw new ClubSyncUnsupportedException();
        if (!response.IsSuccessStatusCode || reply?["ok"]?.GetValue<bool>() != true)
            throw new InvalidOperationException(reply?["message"]?.GetValue<string>() ?? reply?["error"]?.GetValue<string>() ?? $"HTTP {(int)response.StatusCode}");
        return reply;
    }

    /// <summary>A JSON number as a long, whatever numeric type the node holds.</summary>
    public static long? JsonNumber(JsonNode? node) => node is not JsonValue value ? null
        : value.TryGetValue(out long l) ? l : value.TryGetValue(out int i) ? i : value.TryGetValue(out double d) ? (long)d
        : value.TryGetValue(out JsonElement e) && e.ValueKind == JsonValueKind.Number && e.TryGetInt64(out var n) ? n : null;

    private static string Describe(JsonNode? summary)
    {
        if (summary is not JsonObject s) return "";
        long Get(string key) => JsonNumber(s[key]) ?? 0;
        return $"{Get("coins"):N0} coins, {Get("players")} players, {Get("matches")} recorded matches";
    }

    /// <summary>The "Club" step: makes the host play this player's main club (see the class summary).</summary>
    private async Task SyncClubStepAsync(string address, string token, string account, IPAddress? source, bool host)
    {
        Step("Club", null, $"loading your main club '{account}'");
        JsonObject? mine = LoadClubFile(account);
        JsonObject reply = new();
        bool cancelled = false;
        try
        {
            reply = await PostClubAsync(address, source, new JsonObject { ["token"] = token, ["account"] = account, ["mode"] = "auto", ["club"] = mine?.DeepClone() });
            if (reply["action"]?.GetValue<string>() == "conflict")
            {
                var conflict = new ClubConflict(account, host ? "this PC's host" : $"host {address}", (JsonObject)reply["host"]!.DeepClone(),
                    (JsonObject)reply["mine"]!.DeepClone(), reply["message"]?.GetValue<string>() ?? "",
                    DateTimeOffset.TryParse(mine?["savedAt"]?.GetValue<string>(), out var saved) ? saved : null);
                Step("Club", null, $"two different copies of '{account}' were found: waiting for you to choose your main club");
                ClubChoice choice = ClubConflictResolver is null ? ClubChoice.Cancel : await ClubConflictResolver(conflict);
                if (choice == ClubChoice.Cancel) { cancelled = true; reply = conflict.Host; goto Done; }
                reply = await PostClubAsync(address, source, new JsonObject
                {
                    ["token"] = token, ["account"] = account, ["mode"] = choice == ClubChoice.Mine ? "useMine" : "useHost", ["club"] = mine?.DeepClone(),
                });
                if (choice == ClubChoice.Host && reply["club"] is JsonObject chosen)
                {
                    SaveClubFile(account, chosen, "replaced-by-host-copy", keepBackup: true);
                    Step("Club", true, $"you chose the host's copy as your main club ({Describe(reply["host"])}); your previous copy is kept in clubs\\backups");
                    Finish();
                    return;
                }
            }
        }
        catch (ClubSyncUnsupportedException)
        {
            Warn("Club", $"This host's FIFA 21 server is older than 3.0.2 and cannot load your main club: you play this host's own copy of '{account}'. Ask the host to update.");
            return;
        }
        catch (Exception error) when (error is InvalidOperationException or HttpRequestException or TaskCanceledException or IOException)
        {
            StepFail("Club", $"Your main club could not be loaded: {error.Message}");
        }
        Done:
        if (cancelled) StepFail("Club", $"Stopped: no main club was chosen for '{account}'. Nothing was changed; press the button again to choose.");

        switch (reply["action"]?.GetValue<string>())
        {
            case "none":
                Step("Club", true, $"'{account}' is new here and you have no saved club yet: it starts here and becomes your main club");
                break;
            case "adopted":
                SaveClubFile(account, (JsonObject)reply["club"]!, "adopted", keepBackup: true);
                Step("Club", true, $"this host's '{account}' ({Describe(reply["host"])}) is now your main club, saved on this PC");
                break;
            case "host-newer":
                SaveClubFile(account, (JsonObject)reply["club"]!, "host-newer", keepBackup: false);
                Step("Club", true, $"newer progress of '{account}' from this host saved to your PC ({Describe(reply["host"])})");
                break;
            case "imported":
                UpdateClubFileSync(account, reply["sync"]);
                string skipped = reply["skipped"] is JsonObject s && s.Count > 0 ? " (some items this host's catalogue lacks were left out: " + string.Join(", ", s.Select(p => $"{p.Key} {p.Value}")) + ")" : "";
                Step("Club", true, $"your main club '{account}' is loaded on this host ({Describe(reply["host"])}){skipped}");
                break;
            default:
                Step("Club", true, $"your main club '{account}' is up to date on this host ({Describe(reply["host"])})");
                break;
        }
        Finish();

        void Finish()
        {
            clubEndpoint = (address, token, account, source);
            clubTimer?.Dispose();
            clubTimer = new System.Threading.Timer(_ => _ = SaveClubNowAsync(final: false), null, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60));
        }
    }

    /// <summary>
    /// Saves this player's club from the host to this PC (every minute while playing, and once more when the session ends,
    /// with <paramref name="final"/>). Never throws: a failed save is logged and retried next time.
    /// </summary>
    public async Task SaveClubNowAsync(bool final)
    {
        if (clubEndpoint is not { } endpoint) return;
        if (!await clubSaveGate.WaitAsync(final ? TimeSpan.FromSeconds(30) : TimeSpan.Zero)) return;
        try
        {
            JsonObject? file = LoadClubFile(endpoint.Account);
            string? known = file?["sync"]?["version"]?.GetValue<string>();
            JsonObject reply = await PostClubAsync(endpoint.Address, endpoint.Source, new JsonObject
            {
                ["token"] = endpoint.Token, ["account"] = endpoint.Account, ["mode"] = "save", ["knownVersion"] = known,
            });
            if (reply["club"] is JsonObject club)
            {
                SaveClubFile(endpoint.Account, club, "autosave", keepBackup: false);
                Log($"Club '{endpoint.Account}' saved to this PC (generation {reply["sync"]?["generation"]}){(final ? " at the end of the session" : "")}.");
            }
        }
        catch (Exception error) when (error is InvalidOperationException or HttpRequestException or TaskCanceledException or IOException or ClubSyncUnsupportedException or JsonException)
        {
            Log($"Club '{endpoint.Account}' could not be saved to this PC ({error.Message}); it stays on the host and is saved next time.");
        }
        finally
        {
            if (final)
            {
                clubTimer?.Dispose();
                clubTimer = null;
                clubEndpoint = null;
            }
            clubSaveGate.Release();
        }
    }

    /// <summary>The main clubs saved on this PC: account, saved time and summary (for Settings and the README).</summary>
    public IReadOnlyList<(string Account, DateTimeOffset? SavedAt, string Summary)> SavedClubs()
    {
        if (!Directory.Exists(ClubsFolder)) return [];
        return Directory.EnumerateFiles(ClubsFolder, "*.club.json").Where(path => !path.EndsWith(".previous.json", StringComparison.OrdinalIgnoreCase))
            .Select(path => (Path.GetFileName(path)[..^".club.json".Length], LoadClubFile(Path.GetFileName(path)[..^".club.json".Length])))
            .Where(item => item.Item2 is not null)
            .Select(item => (item.Item1, DateTimeOffset.TryParse(item.Item2!["savedAt"]?.GetValue<string>(), out var at) ? at : (DateTimeOffset?)null, Describe(item.Item2!["summary"])))
            .ToList();
    }
}
