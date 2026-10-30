using System.Text.Json;
using Pifa21.SelfHost.Launcher;

// pifa21-play: a launcher for a self-hosted PIFA 21 server. It follows the shared PIFA launcher's contract
// (ultimateteam/pifa15-launcher-handoff.md) but asks the self-host signer for the launch proof:
//   setup --server <https url> [--signer <url>] [--key <player key>] [--game <FIFA21.exe>]
//   login                          sign in with Discord (when the server's signer offers it) instead of a player key
//   status                         the server's health and install version
//   check                          everything play does short of starting FIFA: pack, trust anchors, proof, launch code
//   play [--wine | --windows]      install/update the pack, prove, launch, run the pack, clean up after FIFA exits
//   cleanup                        run the pack's cleanup (removes the hosts entry) on Windows
// On Windows it must run elevated (its manifest asks for it). Under Wine or Proton it uses WineLaunch (experimental).
// The flow itself is LaunchFlow (Pifa21.SelfHost.Client), shared with the GUI.

using var cancel = new CancellationTokenSource();
Console.CancelKeyPress += (_, args) =>
{
    args.Cancel = true;
    cancel.Cancel();
};
var command = args.FirstOrDefault() ?? "help";
try
{
    return command switch
    {
        "setup" => Setup(args),
        "login" => await LoginAsync(cancel.Token),
        "status" => await StatusAsync(cancel.Token),
        "check" => await CheckAsync(cancel.Token),
        "play" => await PlayAsync(args, cancel.Token),
        "cleanup" => await CleanupAsync(cancel.Token),
        _ => Usage(command == "help" ? 0 : 2),
    };
}
catch (Exception error) when (error is ContractException or LaunchRefusedException or HttpRequestException or IOException
                                  or UnauthorizedAccessException or System.ComponentModel.Win32Exception or JsonException)
{
    Console.WriteLine($"[FAILED] {error.Message}");
    return 1;
}
catch (OperationCanceledException)
{
    Console.WriteLine("[FAILED] cancelled");
    return 1;
}

static int Usage(int code)
{
    Console.WriteLine("usage: pifa21-play setup --server <https url> [--signer <url>] [--key <player key>] [--game <FIFA21.exe>]");
    Console.WriteLine("       pifa21-play login | status | check | play [--wine | --windows] | cleanup");
    Console.WriteLine($"settings: {LauncherConfig.FilePath}");
    return code;
}

static int Setup(string[] args)
{
    var config = LauncherConfig.Load();
    if (Option(args, "--server") is { } server) config.Server = ServerApi.RequireSecure(new Uri(server)).GetLeftPart(UriPartial.Authority);
    if (Option(args, "--signer") is { } signer) config.Signer = ServerApi.RequireSecure(new Uri(signer)).ToString();
    if (Option(args, "--key") is { } key) config.SetPlayerKey(key);
    if (Option(args, "--game") is { } game) config.GamePath = LaunchFlow.RequireGame(game);
    config.Save();
    Console.WriteLine($"Saved {LauncherConfig.FilePath}");
    return 0;
}

static async Task<int> LoginAsync(CancellationToken cancel)
{
    var signedIn = await Flow().LoginAsync(DiscordSignIn.OpenBrowser, cancel);
    Console.WriteLine($"[READY] signed in as {signedIn.Name ?? signedIn.DiscordId}{(signedIn.Expires is { } until ? $" until {until:yyyy-MM-dd}" : "")}");
    return 0;
}

static async Task<int> StatusAsync(CancellationToken cancel)
{
    var config = LauncherConfig.Load();
    var health = await Flow(config).StatusAsync(cancel);
    Console.WriteLine($"{health.ServerName ?? config.ServerUri.Host}: {(health.Playable ? "open" : "closed: " + health.Refusal)}; " +
                      $"{health.Players} playing; game address {health.GameAddress ?? "-"}; client pack {health.InstallVersion ?? "-"}");
    return health.Playable ? 0 : 1;
}

static async Task<int> CheckAsync(CancellationToken cancel)
{
    Console.WriteLine($"[READY] {await Flow().CheckAsync(cancel)}");
    return 0;
}

static async Task<int> PlayAsync(string[] args, CancellationToken cancel)
{
    var wine = args.Contains("--wine") || (!args.Contains("--windows") && LaunchFlow.UnderWine);
    await Flow().PlayAsync(wine, cancel);
    return 0;
}

static async Task<int> CleanupAsync(CancellationToken cancel)
{
    await Flow().CleanupAsync(cancel);
    return 0;
}

static LaunchFlow Flow(LauncherConfig? config = null) => new(config ?? LauncherConfig.Load(), text => Console.WriteLine($"[INFO] {text}"));

static string? Option(string[] args, string name)
{
    var index = Array.IndexOf(args, name);
    return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
}
