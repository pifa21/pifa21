using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Pifa21.SelfHost.Launcher;

/// <summary>
/// launcher.json in the player's own folder (%LOCALAPPDATA%\PIFA21\SelfHost, or PIFA21_SELFHOST_HOME): the server,
/// the signer, the player's personal key and the FIFA21.exe to start. Saving changes only the keys given and keeps any
/// others; a malformed file is reported, never overwritten. PIFA21_PLAYER_KEY overrides the saved key.
/// </summary>
public sealed class LauncherConfig
{
    public string? Server { get; set; }
    public string? Signer { get; set; }
    public string? PlayerKey { get; set; }
    public string? GamePath { get; set; }

    /// <summary>Who the key or sign-in belongs to, for display only (the server decides who it really is).</summary>
    public string? Account { get; set; }

    public static string Home =>
        Environment.GetEnvironmentVariable("PIFA21_SELFHOST_HOME") is { Length: > 0 } home
            ? home
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PIFA21", "SelfHost");

    public static string FilePath => Path.Combine(Home, "launcher.json");

    /// <summary>
    /// The server built into this launcher (publish with -p:PifaDefaultServer=https://…), used until a player saves
    /// another, so a player who got the launcher from their operator never types an address.
    /// </summary>
    public static string? DefaultServer =>
        Assembly.GetEntryAssembly()?.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => attribute.Key == "PifaDefaultServer")?.Value is { Length: > 0 } server ? server : null;

    public Uri ServerUri => new(Server ?? throw new ContractException("No server is set: run setup --server https://<your server>."));

    /// <summary>The signer's base URL, ending in a slash; by default /signer/ on the server.</summary>
    public Uri SignerUri
    {
        get
        {
            var text = Signer is { Length: > 0 } signer ? signer : new Uri(ServerUri, "/signer/").ToString();
            return new Uri(text.EndsWith('/') ? text : text + "/");
        }
    }

    public string RequirePlayerKey() =>
        Environment.GetEnvironmentVariable("PIFA21_PLAYER_KEY") is { Length: > 0 } key ? key
        : PlayerKey ?? throw new ContractException("Not signed in: run login (Discord) or setup --key <your key from the server operator>.");

    /// <summary>Saves a key from the operator (a21_) or a pasted Discord session (a21s_); the account name is unknown until a launch.</summary>
    public void SetPlayerKey(string key)
    {
        key = key.Trim();
        if (!key.StartsWith("a21_", StringComparison.Ordinal) && !key.StartsWith("a21s_", StringComparison.Ordinal))
            throw new ContractException("A player key starts with a21_.");
        PlayerKey = key;
        Account = null;
    }

    public static LauncherConfig Load()
    {
        var node = ReadNode();
        return new LauncherConfig
        {
            Server = (string?)node["server"] ?? DefaultServer,
            Signer = (string?)node["signer"],
            PlayerKey = (string?)node["playerKey"],
            GamePath = (string?)node["gamePath"],
            Account = (string?)node["account"],
        };
    }

    public void Save()
    {
        var node = ReadNode();
        node["server"] = Server;
        node["signer"] = Signer;
        node["playerKey"] = PlayerKey;
        node["gamePath"] = GamePath;
        node["account"] = Account;
        Directory.CreateDirectory(Home);
        var temporary = FilePath + ".tmp";
        File.WriteAllText(temporary, node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.Move(temporary, FilePath, overwrite: true);
    }

    private static JsonObject ReadNode()
    {
        if (!File.Exists(FilePath)) return [];
        try
        {
            return JsonNode.Parse(File.ReadAllText(FilePath)) as JsonObject
                   ?? throw new ContractException($"{FilePath} is not a JSON object; fix or remove it.");
        }
        catch (JsonException error)
        {
            throw new ContractException($"{FilePath} is not valid JSON ({error.Message}); fix or remove it.");
        }
    }
}
