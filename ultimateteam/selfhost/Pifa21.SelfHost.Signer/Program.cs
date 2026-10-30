using System.Security.Cryptography;
using System.Text;
using Pifa21.SelfHost.Signer;

// pifa21-signer: the account service a self-hosted PIFA 21 server trusts for launches (LAUNCH_ISSUER and
// LAUNCH_ES256_PUBLIC_KEY in the server's .env). Players hold a personal key from add-player; the launcher trades it
// for a short-lived assertion at POST /signer/v1/launch-proof and sends that to the server's POST /client/launch.
// Settings come from the environment: SIGNER_DATA_DIR (signing-key.pem and players.json), SIGNER_ISSUER,
// SIGNER_LISTEN (default http://127.0.0.1:18449, loopback: publish it through the HTTPS proxy) and
// SIGNER_LIFETIME_SECONDS (default 60, at most 120).
// Discord sign-in (optional) needs DISCORD_CLIENT_ID, DISCORD_CLIENT_SECRET and SIGNER_PUBLIC_URL (the signer's https
// address); SIGNER_DISCORD_ACCESS is "listed" (default: only players.json ids) or "any", and SIGNER_SESSION_DAYS sets how
// long a launcher stays signed in (default 30). SIGNER_ADMIN_LISTEN (default http://127.0.0.1:18450, "off" disables)
// serves the operator's player list at /admin/ for an SSH tunnel; never publish it through the proxy.

var command = args.FirstOrDefault() ?? "help";
var dataDir = Environment.GetEnvironmentVariable("SIGNER_DATA_DIR") is { Length: > 0 } configured
    ? configured
    : Path.Combine(AppContext.BaseDirectory, "signer-data");
var keyPath = Path.Combine(dataDir, "signing-key.pem");
var store = new PlayerKeyStore(Path.Combine(dataDir, "players.json"));
var sessions = new SessionStore(Path.Combine(dataDir, "sessions.json"));

try
{
    switch (command)
    {
        case "generate-key":
            return GenerateKey(args.Contains("--force"));
        case "public-key":
            using (var key = LoadKey())
            {
                Console.WriteLine(LaunchProofSigner.PublicKeyLine(key));
            }
            return 0;
        case "add-player":
        {
            var id = Option(args, "--discord-id") ?? throw new ArgumentException("add-player needs --discord-id <id>.");
            var key = store.Add(id, Option(args, "--name"));
            if (args.Contains("--no-key"))
            {
                // Discord sign-in only: the key is made (players.json needs one) but never shown, so nobody holds it.
                Console.WriteLine($"Added player {id}; they sign in with Discord (no personal key).");
                return 0;
            }
            Console.WriteLine($"Added player {id}. Their personal key (shown once, give it to them privately):");
            Console.WriteLine(key);
            return 0;
        }
        case "remove-player":
        {
            var id = Option(args, "--discord-id") ?? throw new ArgumentException("remove-player needs --discord-id <id>.");
            var removed = store.Remove(id);
            var ended = sessions.Revoke(id);
            Console.WriteLine(removed || ended > 0 ? $"Removed player {id} ({ended} Discord session(s) ended)." : $"No player {id}.");
            return 0;
        }
        case "list-players":
            foreach (var player in store.Load()) Console.WriteLine($"{player.DiscordId}\t{player.Name ?? "-"}\tadded {player.Added:u}");
            return 0;
        case "serve":
            await ServeAsync();
            return 0;
        default:
            Console.WriteLine("usage: pifa21-signer generate-key [--force] | public-key | add-player --discord-id <id> [--name <name>] [--no-key]");
            Console.WriteLine("       | remove-player --discord-id <id> | list-players | serve");
            return command == "help" ? 0 : 2;
    }
}
catch (Exception error) when (error is ArgumentException or InvalidOperationException or InvalidDataException or IOException
                                  or CryptographicException or UnauthorizedAccessException)
{
    Console.Error.WriteLine($"pifa21-signer: {error.Message}");
    return 1;
}

int GenerateKey(bool force)
{
    if (File.Exists(keyPath) && !force)
    {
        // A new key locks every player out until the server's LAUNCH_ES256_PUBLIC_KEY is changed to match.
        Console.Error.WriteLine($"pifa21-signer: {keyPath} already exists; pass --force to replace it (the server's public key must then change too).");
        return 1;
    }
    Directory.CreateDirectory(dataDir);
    using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var temporary = keyPath + ".tmp";
    File.WriteAllText(temporary, key.ExportPkcs8PrivateKeyPem() + "\n", Encoding.ASCII);
    if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    File.Move(temporary, keyPath, overwrite: true);
    Console.WriteLine($"Wrote {keyPath}. Put this in the server's .env as LAUNCH_ES256_PUBLIC_KEY:");
    Console.WriteLine(LaunchProofSigner.PublicKeyLine(key));
    return 0;
}

ECDsa LoadKey()
{
    if (!File.Exists(keyPath)) throw new IOException($"{keyPath} is missing; run generate-key first.");
    var key = ECDsa.Create();
    try
    {
        key.ImportFromPem(File.ReadAllText(keyPath));
        return key;
    }
    catch
    {
        key.Dispose();
        throw;
    }
}

async Task ServeAsync()
{
    var issuer = Environment.GetEnvironmentVariable("SIGNER_ISSUER");
    if (string.IsNullOrWhiteSpace(issuer)) throw new ArgumentException("Set SIGNER_ISSUER (the server's LAUNCH_ISSUER must be the same text).");
    var lifetime = int.TryParse(Environment.GetEnvironmentVariable("SIGNER_LIFETIME_SECONDS"), out var seconds) ? seconds : 60;
    var listen = Environment.GetEnvironmentVariable("SIGNER_LISTEN") is { Length: > 0 } url ? url : "http://127.0.0.1:18449";
    DiscordSettings? discord = null;
    if (Environment.GetEnvironmentVariable("DISCORD_CLIENT_ID") is { Length: > 0 } clientId)
    {
        var access = Environment.GetEnvironmentVariable("SIGNER_DISCORD_ACCESS") is { Length: > 0 } mode ? mode : "listed";
        if (access is not ("listed" or "any")) throw new ArgumentException("SIGNER_DISCORD_ACCESS must be listed or any.");
        discord = new DiscordSettings(clientId, Environment.GetEnvironmentVariable("DISCORD_CLIENT_SECRET") ?? "",
            Environment.GetEnvironmentVariable("SIGNER_PUBLIC_URL") ?? "", access == "any",
            int.TryParse(Environment.GetEnvironmentVariable("SIGNER_SESSION_DAYS"), out var days) ? days : 30);
    }
    // Refuse to start on a malformed players.json or sessions.json rather than on the first launch.
    store.Load();
    sessions.Load();
    // The admin page (players, keys, sign-ins) on its own loopback port, for an SSH tunnel; "off" disables it.
    var adminListen = Environment.GetEnvironmentVariable("SIGNER_ADMIN_LISTEN") is { Length: > 0 } admin ? admin : "http://127.0.0.1:18450";
    var app = SignerHost.Build(new SignerOptions(issuer, listen, lifetime, discord, adminListen == "off" ? null : adminListen), LoadKey(), store, sessions);
    if (discord is not null)
        app.Logger.LogInformation("Discord sign-in on ({Access} accounts); Discord must redirect to {Redirect}",
            discord.AnyAccount ? "any" : "listed", discord.PublicUrl.TrimEnd('/') + "/v1/discord/callback");
    await app.RunAsync();
}

static string? Option(string[] args, string name)
{
    var index = Array.IndexOf(args, name);
    return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
}
