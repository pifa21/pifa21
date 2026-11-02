using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace AntiRevival.Launcher;

/// <summary>
/// One launcher that updates itself in place (owner, 2026-11-02). At every start, before anything else:
///  1. a copy of a newer launcher started from elsewhere (e.g. downloaded from 4.0.2's update notice) takes the place of
///     the player's launcher (the path every launcher records in launcher-location.json) and starts from there;
///  2. the launcher asks the server for the current version (http://&lt;VPS&gt;/launcher/latest.json:
///     {version, download, sha256}); a newer one is downloaded beside the exe, checked against its SHA-256, swapped in
///     (the running exe is renamed to .old, removed at the next start) and started.
/// Any failure (offline, no write access, wrong hash) leaves the launcher as it is; the app then shows the update notice.
/// </summary>
internal static class SelfUpdate
{
    private const string LatestUrl = "http://20.217.82.57/launcher/latest.json";

    /// <summary>True when another launcher was started and this one must exit.</summary>
    public static async Task<bool> RunAsync(string[] args, IProgress<string> progress, Version? bundled)
    {
        string? exe = Environment.ProcessPath;
        if (exe is null || bundled is null) return false;
        TryDelete(exe + ".old");
        TryDelete(exe + ".download");
        if (args.Contains("--installed-from") && args.SkipWhile(a => a != "--installed-from").Skip(1).FirstOrDefault() is { } copy)
            RemoveIdenticalCopy(copy, exe);
        // A sandbox (tests) never touches the player's launcher, unless a test names its own update source.
        string? url = Environment.GetEnvironmentVariable("ANTIREVIVAL_UPDATE_URL") ?? (AppPaths.IsSandbox ? null : LatestUrl);
        if (await ReplaceOlderInstallAsync(exe, bundled, args, progress)) return true;
        if (url is null) return false;
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(6) };
            JsonNode? latest = JsonNode.Parse(await http.GetStringAsync(url));
            if (!Version.TryParse(latest?["version"]?.GetValue<string>(), out Version? version) || version <= bundled) return false;
            string? download = latest?["download"]?.GetValue<string>();
            string? sha256 = latest?["sha256"]?.GetValue<string>();
            if (download is null || sha256 is not { Length: 64 } ||
                !Uri.TryCreate(download, UriKind.Absolute, out Uri? uri) || uri.Scheme is not ("http" or "https"))
            {
                SingleFileBootstrap.Log($"Update {version}: no download or SHA-256 in latest.json; the app shows the notice instead.");
                return false;
            }
            string staged = exe + ".download";
            progress.Report($"Updating Anti Revival to {version}…|0");
            using (HttpClient big = new() { Timeout = TimeSpan.FromMinutes(30) })
            using (HttpResponseMessage response = await big.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead))
            {
                response.EnsureSuccessStatusCode();
                long total = response.Content.Headers.ContentLength ?? 0;
                await using Stream source = await response.Content.ReadAsStreamAsync();
                await using FileStream target = File.Create(staged);
                byte[] buffer = new byte[1 << 16];
                long done = 0;
                int read, lastPercent = -1;
                while ((read = await source.ReadAsync(buffer)) > 0)
                {
                    await target.WriteAsync(buffer.AsMemory(0, read));
                    done += read;
                    int percent = total > 0 ? (int)(100 * done / total) : 0;
                    if (percent != lastPercent) progress.Report($"Updating Anti Revival to {version}…|{lastPercent = percent}");
                }
            }
            if (!string.Equals(await HashAsync(staged), sha256, StringComparison.OrdinalIgnoreCase))
            {
                TryDelete(staged);
                SingleFileBootstrap.Log($"Update {version}: the download did not match its SHA-256; not installed.");
                return false;
            }
            Swap(exe, staged);
            SingleFileBootstrap.Log($"Updated in place from {bundled} to {version}.");
            Start(exe, args.Where(a => a != "--installed-from").ToArray());
            return true;
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or IOException or UnauthorizedAccessException
                                         or System.Text.Json.JsonException or InvalidOperationException)
        {
            SingleFileBootstrap.Log($"Update check failed ({error.GetType().Name}: {error.Message}); starting this version.");
            TryDelete(exe + ".download");
            return false;
        }
    }

    /// <summary>
    /// This exe is newer than the launcher the player uses (recorded by every launcher at start) and runs from somewhere
    /// else: it replaces that launcher in place and starts it, so the player keeps one launcher where it always was.
    /// </summary>
    private static async Task<bool> ReplaceOlderInstallAsync(string exe, Version bundled, string[] args, IProgress<string> progress)
    {
        (string? recorded, _, Version? version) = RuntimeStore.ReadLauncherLocation();
        if (recorded is null || version is null || version >= bundled || !File.Exists(recorded) ||
            string.Equals(Path.GetFullPath(recorded), Path.GetFullPath(exe), StringComparison.OrdinalIgnoreCase))
            return false;
        try
        {
            progress.Report($"Updating your Anti Revival launcher to {bundled}…");
            string staged = recorded + ".download";
            await using (FileStream source = File.OpenRead(exe))
            await using (FileStream target = File.Create(staged))
                await source.CopyToAsync(target);
            Swap(recorded, staged);
            SingleFileBootstrap.Log($"Replaced the launcher at {recorded} ({version}) with {bundled} from {exe}.");
            Start(recorded, [.. args, "--installed-from", exe]);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            SingleFileBootstrap.Log($"Could not replace the launcher at {recorded}: {error.Message}; this copy runs instead.");
            return false;
        }
    }

    /// <summary>The running (or old) exe is renamed, which Windows allows, and the new one takes its name.</summary>
    private static void Swap(string exe, string staged)
    {
        string old = exe + ".old";
        TryDelete(old);
        File.Move(exe, old);
        try { File.Move(staged, exe); }
        catch { File.Move(old, exe); throw; }
    }

    /// <summary>The downloaded copy that installed itself, when it is byte-for-byte this launcher (never any other file).</summary>
    private static void RemoveIdenticalCopy(string copy, string exe)
    {
        try
        {
            if (File.Exists(copy) && !string.Equals(Path.GetFullPath(copy), Path.GetFullPath(exe), StringComparison.OrdinalIgnoreCase) &&
                new FileInfo(copy).Length == new FileInfo(exe).Length && Hash(copy) == Hash(exe))
            {
                for (int attempt = 0; attempt < 20 && File.Exists(copy); attempt++)
                {
                    try { File.Delete(copy); } catch (IOException) { Thread.Sleep(250); }   // the copy may still be exiting
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static void Start(string exe, string[] args)
    {
        var start = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe)! };
        foreach (string arg in args) start.ArgumentList.Add(arg);
        Process.Start(start);
    }

    // Synchronous on purpose: this runs on the UI thread before any window, where blocking on an async hash deadlocks.
    private static string Hash(string path)
    {
        using FileStream stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static async Task<string> HashAsync(string path)
    {
        await using FileStream stream = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream));
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
