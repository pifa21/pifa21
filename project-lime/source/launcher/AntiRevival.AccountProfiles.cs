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
    private const string DefaultHost = "kevin", DefaultGuest = "kevin";

    private static readonly HashSet<string> RetiredAccounts = new(StringComparer.OrdinalIgnoreCase)
    {
        "HeftyBoy", "asouljasdream", "asouljadream"
    };

    /// <summary>Null when valid, otherwise why (the same rule both games' servers apply).</summary>
    public static string? Problem(string account) => IsRetired(account) ? "This account has been removed. Choose another account."
        : !AccountName().IsMatch(account ?? "") ? "Account names are 3-16 letters, digits, '_', '.' or '-' (no spaces)."
        : null;

    /// <summary>The defaults, then every saved name except retired accounts; a name differing only in case is listed once.</summary>
    public IReadOnlyList<string> All()
    {
        MigrateRetiredAccount();
        var saved = (load()["accounts"] as JsonArray ?? []).Select(ReadString).Where(name => name is not null && Problem(name) is null).Select(name => name!);
        return Defaults.Concat(saved).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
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
