using System.IO;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AntiRevival.Launcher;

/// <summary>
/// The account names a game's Host &amp; Play and Join &amp; Play choose from, saved in that game's own settings. Names are
/// unique case-insensitively (the hosts' servers serve one account per name), the defaults are always offered, and the
/// Host and Join selections are kept separately.
/// </summary>
internal sealed partial class AccountProfiles(Func<JsonObject> load, Action<Action<JsonObject>> save)
{
    public static readonly string[] Defaults = ["kevin", "regeed", "kxyn", "Cesar", "jake", "Lime"];

    /// <summary>
    /// Accounts the owner added in Anti Revival Tools (http://&lt;VPS&gt;/launcher/accounts.json, a JSON list of names), so a
    /// new account reaches every launcher without an update; cached for starts without the server.
    /// </summary>
    public static IReadOnlyList<string> ServerAccounts { get; private set; } = ReadServerCache();

    private static string ServerCachePath => Path.Combine(AppPaths.Fifa21Local, "server-accounts.json");

    private static IReadOnlyList<string> ReadServerCache()
    {
        try { return File.Exists(ServerCachePath) ? ParseServerList(File.ReadAllText(ServerCachePath)) : []; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>Valid, unique names from the server's list (anything else in it is ignored).</summary>
    public static IReadOnlyList<string> ParseServerList(string json)
    {
        try
        {
            return (JsonNode.Parse(json) as JsonArray ?? []).Select(ReadString).Where(n => n is not null && Problem(n) is null)
                .Select(n => n!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (System.Text.Json.JsonException) { return []; }
    }

    /// <summary>Downloads the server's list; true when it changed (the caller refreshes its account box).</summary>
    public static async Task<bool> RefreshServerAccountsAsync(string url)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
            string json = await http.GetStringAsync(url);
            IReadOnlyList<string> list = ParseServerList(json);
            if (list.SequenceEqual(ServerAccounts, StringComparer.Ordinal)) return false;
            ServerAccounts = list;
            Directory.CreateDirectory(Path.GetDirectoryName(ServerCachePath)!);
            File.WriteAllText(ServerCachePath, new JsonArray(list.Select(n => (JsonNode)n).ToArray()).ToJsonString());
            return true;
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
    private const string DefaultHost = "kevin", DefaultGuest = "kevin";

    private static readonly HashSet<string> RetiredAccounts = new(StringComparer.OrdinalIgnoreCase)
    {
        "HeftyBoy", "asouljasdream", "asouljadream"
    };

    /// <summary>Null when valid, otherwise why (the same rule both games' servers apply).</summary>
    public static string? Problem(string account) => IsRetired(account) ? "This account has been removed. Choose another account."
        : !AccountName().IsMatch(account ?? "") ? "Account names are 3-16 letters, digits, '_', '.' or '-' (no spaces)."
        : null;

    /// <summary>The defaults, the owner's server accounts, then every saved name except retired accounts; a name differing only
    /// in case is listed once.</summary>
    public IReadOnlyList<string> All()
    {
        MigrateRetiredAccount();
        var saved = (load()["accounts"] as JsonArray ?? []).Select(ReadString).Where(name => name is not null && Problem(name) is null).Select(name => name!);
        return Defaults.Concat(ServerAccounts).Concat(saved).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public string Selected(bool host) => load()[host ? "hostAccount" : "guestAccount"]?.GetValue<string>() is { } name && Problem(name) is null
        ? name : host ? DefaultHost : DefaultGuest;

    /// <summary>Saves a name that was used (its first spelling is kept) and makes it the action's selection.</summary>
    public void Remember(bool host, string account)
    {
        if (Problem(account) is { } problem) throw new ArgumentException(problem, nameof(account));
        var accounts = All().ToList();
        string canonical = accounts.FirstOrDefault(name => string.Equals(name, account, StringComparison.OrdinalIgnoreCase)) ?? account;
        if (!accounts.Contains(canonical, StringComparer.OrdinalIgnoreCase)) accounts.Add(canonical);
        save(settings =>
        {
            settings["accounts"] = new JsonArray(accounts.Select(name => (JsonNode)name).ToArray());
            settings[host ? "hostAccount" : "guestAccount"] = canonical;
        });
    }

    private void MigrateRetiredAccount()
    {
        JsonObject settings = load();
        JsonArray? current = settings["accounts"] as JsonArray;
        bool validArray = current is not null || !settings.ContainsKey("accounts") || settings["accounts"] is null;
        bool hasRetired = current?.Any(node => IsRetired(ReadString(node))) == true;
        bool hasCesar = current?.Any(node => string.Equals(ReadString(node), "Cesar", StringComparison.OrdinalIgnoreCase)) == true;
        bool retiredSelection = IsRetired(ReadString(settings["hostAccount"])) || IsRetired(ReadString(settings["guestAccount"]));
        if ((!hasRetired && hasCesar && !retiredSelection) || !validArray) return;

        save(target =>
        {
            if (target["accounts"] is JsonArray || target["accounts"] is null)
            {
                var retained = (target["accounts"] as JsonArray ?? []).Where(node => !IsRetired(ReadString(node)))
                    .Select(node => node?.DeepClone()).ToList();
                if (!retained.Any(node => string.Equals(ReadString(node), "Cesar", StringComparison.OrdinalIgnoreCase)))
                    retained.Add(JsonValue.Create("Cesar"));
                target["accounts"] = new JsonArray(retained.ToArray());
            }
            if (IsRetired(ReadString(target["hostAccount"]))) target["hostAccount"] = DefaultHost;
            if (IsRetired(ReadString(target["guestAccount"]))) target["guestAccount"] = DefaultGuest;
        });
    }

    private static bool IsRetired(string? account) => account is not null && RetiredAccounts.Contains(account);

    private static string? ReadString(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    [GeneratedRegex("^[A-Za-z0-9_.-]{3,16}$")]
    private static partial Regex AccountName();
}
