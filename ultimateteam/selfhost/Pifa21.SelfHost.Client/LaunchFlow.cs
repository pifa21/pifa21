using System.Text.Json;
using System.Text.RegularExpressions;

namespace Pifa21.SelfHost.Launcher;

/// <summary>
/// What the console launcher and the GUI both do, in one place: status, Discord sign-in, the check, play and cleanup.
/// Progress goes to <c>info</c>; refusals are <see cref="LaunchRefusedException"/> or <see cref="ContractException"/>.
/// </summary>
public sealed partial class LaunchFlow(LauncherConfig config, Action<string> info)
{
    [GeneratedRegex("^[A-Za-z0-9._]{2,32}$")] private static partial Regex DirectUsernamePattern();

    /// <summary>Whether this process runs under Wine or Proton.</summary>
    public static bool UnderWine => OperatingSystem.IsWindows() && Native.IsWine();

    public static string LogsFolder => Path.Combine(LauncherConfig.Home, "logs", "fifa21");

    /// <summary>Present from the start of a Windows Play until its cleanup has run, so an interrupted run is noticed.</summary>
    private static string RunMarker => Path.Combine(LauncherConfig.Home, "play-running");

    /// <summary>A Play did not get to its cleanup (the PC or launcher stopped) and FIFA is no longer running.</summary>
    public static bool InterruptedRun => File.Exists(RunMarker) && !PackRunner.GameRunning();

    /// <summary>Called once FIFA 21 has started and the launcher is waiting for it to close.</summary>
    public Action? GameStarted { get; init; }

    public async Task<HealthReport> StatusAsync(CancellationToken cancel)
    {
        using var api = Api();
        return await api.HealthAsync(null, null, cancel);
    }

    public async Task<bool> DiscordAvailableAsync(CancellationToken cancel)
    {
        using var api = Api();
        return await api.DiscordSignInAsync(cancel);
    }

    /// <summary>Signs in with Discord and saves the session as the player key.</summary>
    public async Task<SignedIn> LoginAsync(Action<Uri> openBrowser, CancellationToken cancel)
    {
        using var api = Api();
        var signedIn = await DiscordSignIn.RunAsync(api, openBrowser, info, TimeSpan.FromMinutes(5), cancel);
        config.PlayerKey = signedIn.SessionKey;
        config.Account = signedIn.Name ?? signedIn.DiscordId;
        config.Save();
        return signedIn;
    }

    /// <summary>The whole handshake without FIFA: proves the key, the signer, the server and the pack fit together.</summary>
    public async Task<string> CheckAsync(CancellationToken cancel)
    {
        using var api = Api();
        var (install, _, grant, proof) = await PrepareAsync(api, UnderWine, cancel);
        return $"check passed: client pack {Path.GetFileName(install)}, trust anchors, proof for {proof.Name ?? proof.DiscordId}, " +
               $"launch code issued (unused; it expires) for {grant.GameAddress}{(UnderWine ? "; running under Wine" : "")}";
    }

    /// <summary>Starts FIFA through the client pack and returns once it has closed and the pack has cleaned up.</summary>
    public async Task PlayAsync(bool wine, CancellationToken cancel)
    {
        var gamePath = RequireGame(config.GamePath ?? throw new ContractException("No game is set: choose your FIFA21.exe first."));
        if (!OperatingSystem.IsWindows()) throw new ContractException("Play runs on Windows, or inside Wine/Proton on Linux (see linux/README.md).");
        using var api = Api();
        var (install, anchors, grant, proof) = await PrepareAsync(api, wine, cancel);
        Directory.CreateDirectory(LogsFolder);
        if (wine)
        {
            await WineLaunch.RunAsync(install, gamePath, anchors, LogsFolder, grant, api.Server.Authority, info, cancel);
            return;
        }

        var plan = ReadPlan(install, gamePath, grant.GameAddress);
        var environment = new Dictionary<string, string> { ["PIFA21_MATH_REPORT_HOSTS"] = api.Server.Authority };
        // Start-PIFA21.ps1 refuses a username outside this pattern for a direct copy's anadius.cfg, so only such a name is passed.
        if (proof.Name is { } name && DirectUsernamePattern().IsMatch(name)) environment["PIFA21_DISCORD_USERNAME"] = name;
        File.WriteAllText(RunMarker, DateTimeOffset.UtcNow.ToString("O"));
        try
        {
            await PackRunner.RunAsync(plan.Start, install, grant.Code, environment, info, cancel);
            info("FIFA 21 is running; PIFA cleans up when it closes");
            GameStarted?.Invoke();
            await PackRunner.WaitForGameExitAsync(cancel);
        }
        finally
        {
            if (plan.Cleanup is { } cleanup)
            {
                try
                {
                    await PackRunner.RunAsync(cleanup, install, null, new Dictionary<string, string>(), info, CancellationToken.None);
                    File.Delete(RunMarker);
                }
                catch (LaunchRefusedException error) { info($"cleanup: {error.Message}"); }
            }
            else File.Delete(RunMarker);
        }
    }

    /// <summary>Runs the installed pack's cleanup (removes the hosts entry) after an interrupted run.</summary>
    public async Task CleanupAsync(CancellationToken cancel)
    {
        var install = Directory.Exists(LauncherConfig.Home)
            ? Directory.EnumerateDirectories(LauncherConfig.Home, "runtime-*").FirstOrDefault(dir => File.Exists(Path.Combine(dir, ".pifa21-installed")))
            : null;
        if (install is null)
        {
            // Nothing was ever installed, so nothing was changed that needs undoing.
            File.Delete(RunMarker);
            throw new ContractException("No client pack is installed.");
        }
        var plan = ReadPlan(install, config.GamePath ?? string.Empty, "0.0.0.0");
        if (plan.Cleanup is not null) await PackRunner.RunAsync(plan.Cleanup, install, null, new Dictionary<string, string>(), info, cancel);
        File.Delete(RunMarker);
    }

    public static string RequireGame(string path)
    {
        var full = Path.GetFullPath(path);
        if (!File.Exists(full) || Path.GetFileName(full) is not ("FIFA21.exe" or "FIFA21_Trial.exe"))
            throw new ContractException("The game must be the installed FIFA21.exe.");
        return full;
    }

    private ServerApi Api() => new(config.ServerUri, config.SignerUri);

    private async Task<(string Install, string Anchors, LaunchGrant Grant, LaunchProof Proof)> PrepareAsync(ServerApi api, bool wine, CancellationToken cancel)
    {
        var playerKey = config.RequirePlayerKey();
        var health = await api.HealthAsync(null, null, cancel);
        if (!health.Playable) throw new LaunchRefusedException($"The server is not open: {health.Refusal}");
        var manifest = await api.InstallManifestAsync(cancel);
        var install = await PackInstaller.EnsurePackAsync(api, manifest, LauncherConfig.Home, info, cancel);
        var anchors = await PackInstaller.SyncTrustAnchorsAsync(api, install, cancel);
        // The proof is fetched immediately before the launch: the server accepts it for at most two minutes, once.
        var proof = await api.LaunchProofAsync(playerKey, cancel);
        // Under Wine no Windows build is sent: Wine's maths are not any Windows group's (see linux/README.md).
        var grant = await api.LaunchAsync(proof, wine ? null : WindowsBuild(), health.GameAddress, cancel);
        info($"Launch accepted for {proof.Name ?? proof.DiscordId}; FIFA connects to {grant.GameAddress}");
        if (config.Account != (proof.Name ?? proof.DiscordId))
        {
            config.Account = proof.Name ?? proof.DiscordId;
            config.Save();
        }
        return (install, anchors, grant, proof);
    }

    private static RuntimePlan ReadPlan(string install, string game, string address)
    {
        using var runtime = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(install, "runtime.json")));
        var values = new Dictionary<string, string> { ["install"] = install, ["game"] = game, ["gameAddress"] = address, ["logs"] = LogsFolder };
        return RuntimePlanReader.Read(install, runtime.RootElement, values, Environment.GetFolderPath(Environment.SpecialFolder.Windows));
    }

    private static string? WindowsBuild()
    {
        if (!OperatingSystem.IsWindows()) return null;
        using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
        return key?.GetValue("CurrentBuildNumber") is string build && key.GetValue("UBR") is int revision ? $"{build}.{revision}" : null;
    }
}
