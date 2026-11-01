using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using AntiRevival.Launcher;

namespace AntiRevival.Updater;

internal enum UpdateOutcome { Updated, AlreadyCurrent, Blocked, Failed }

internal sealed record UpdateResult(UpdateOutcome Outcome, string Message);

/// <summary>A problem the player can fix (close the launcher, free disk space…) and then retry; nothing was changed.</summary>
internal sealed class UpdateBlockedException(string message) : Exception(message);

/// <summary>
/// Applies the update package embedded in this exe to the installed launcher runtime (see <see cref="RuntimeStore"/>).
/// <list type="number">
/// <item>Reads the package: update.json (version, launcher API, SHA-256 of the full manifest), the full
/// payload-manifest.json of the new version, and files/… holding only the files that changed.</item>
/// <item>Finds the installed runtimes and their versions, and refuses while the launcher or its services run.</item>
/// <item>Builds the new runtime in a hidden staging folder: each changed file from the package, each unchanged file
/// copied from an installed runtime. Every file is checked against its SHA-256 as it is written.</item>
/// <item>Marks the folder complete, moves it into place, verifies every file again, then switches active.json to it in
/// one atomic replace and reads it back.</item>
/// </list>
/// Until the switch the installed runtime is untouched and stays the one the launcher uses; any failure removes the
/// staging folder and the update can simply be run again. Only the components folder is written: clubs, squads,
/// players, coins, settings and logs (FIFA21Online, FIFA20Online, FIFA21LocalFUT) are never read or changed.
/// </summary>
internal sealed class UpdateEngine
{
    public const string PackageResourceName = "AntiRevival.UpdatePackage.zip";
    private const string UpdateInfoName = "update.json";
    private const string FilesPrefix = "files/";

    private readonly Func<Stream?> openPackage;
    private readonly IProgress<string> status;
    private readonly IProgress<double> fraction;

    public UpdateEngine(Func<Stream?> openPackage, IProgress<string> status, IProgress<double> fraction)
    {
        this.openPackage = openPackage;
        this.status = status;
        this.fraction = fraction;
    }

    public Version? PackageVersion { get; private set; }
    public Version? InstalledVersion { get; private set; }

    public static string LogPath => Path.Combine(AppPaths.BootstrapLogs, "updater.log");

    public static void Log(string message)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.BootstrapLogs);
            File.AppendAllText(LogPath, $"[{DateTimeOffset.Now:O}] {message}\r\n");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Reads the version of the embedded package without changing anything.</summary>
    public Version? ReadPackageVersion()
    {
        try
        {
            using Stream? stream = openPackage();
            if (stream is null) return null;
            using ZipArchive zip = new(stream, ZipArchiveMode.Read);
            return ReadInfo(zip).Version;
        }
        catch (Exception error) when (error is IOException or InvalidDataException) { return null; }
    }

    public async Task<UpdateResult> RunAsync(CancellationToken cancellationToken)
    {
        string? staging = null;
        try
        {
            UpdateResult result = await ApplyAsync(path => staging = path, cancellationToken);
            Log($"{result.Outcome}: {result.Message}");
            return result;
        }
        catch (UpdateBlockedException blocked)
        {
            Log($"Blocked: {blocked.Message}");
            return new UpdateResult(UpdateOutcome.Blocked, blocked.Message);
        }
        catch (Exception error)
        {
            Log($"Failed: {error}");
            return new UpdateResult(UpdateOutcome.Failed,
                $"The update did not finish: {error.Message}\n\nYour installed launcher was not changed and still works. Press Retry to try again.");
        }
        finally
        {
            if (staging is not null) TryDelete(staging);
        }
    }

    private sealed record PackageInfo(Version Version, int StubApi, string ManifestSha256, string[] From);

    private sealed record Installed(string Directory, Version Version);

    private static PackageInfo ReadInfo(ZipArchive zip)
    {
        ZipArchiveEntry entry = zip.GetEntry(UpdateInfoName) ?? throw new InvalidDataException("The update package has no update.json.");
        using StreamReader reader = new(entry.Open());
        JsonNode node = JsonNode.Parse(reader.ReadToEnd()) ?? throw new InvalidDataException("update.json is empty.");
        Version version = Version.Parse(node["version"]!.GetValue<string>());
        int api = node["stubApi"]!.GetValue<int>();
        string sha = node["manifestSha256"]!.GetValue<string>();
        string[] from = node["from"]?.AsArray().Select(item => item!.GetValue<string>()).ToArray() ?? [];
        return new PackageInfo(version, api, sha, from);
    }

    private async Task<UpdateResult> ApplyAsync(Action<string> stagingCreated, CancellationToken cancellationToken)
    {
        status.Report("Reading the update…");
        await using Stream package = openPackage()
            ?? throw new InvalidDataException("This updater was built without its update package. Ask for a complete updater file.");
        using ZipArchive zip = new(package, ZipArchiveMode.Read);
        PackageInfo info = ReadInfo(zip);
        PackageVersion = info.Version;

        // The package's own integrity: the manifest must hash to the value in update.json, and every file in it must
        // belong to the manifest with the listed length (its SHA-256 is checked as it is extracted).
        ZipArchiveEntry manifestEntry = zip.GetEntry(RuntimeStore.ManifestName) ?? throw new InvalidDataException("The update package has no manifest.");
        byte[] manifestBytes;
        await using (Stream source = manifestEntry.Open())
        using (MemoryStream buffer = new())
        {
            await source.CopyToAsync(buffer, cancellationToken);
            manifestBytes = buffer.ToArray();
        }
        string manifestSha = Convert.ToHexString(SHA256.HashData(manifestBytes));
        if (!string.Equals(manifestSha, info.ManifestSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The update package is damaged (its manifest does not match). Ask for the updater file again.");
        List<PayloadEntry> manifest = RuntimeStore.ParseManifest(System.Text.Encoding.UTF8.GetString(manifestBytes));
        Dictionary<string, PayloadEntry> byPath = manifest.ToDictionary(entry => RuntimeStore.NormalizeRelativePath(entry.Path), StringComparer.OrdinalIgnoreCase);
        Dictionary<string, ZipArchiveEntry> packaged = new(StringComparer.OrdinalIgnoreCase);
        foreach (ZipArchiveEntry entry in zip.Entries.Where(entry => entry.FullName.StartsWith(FilesPrefix, StringComparison.Ordinal) && entry.Name.Length > 0))
        {
            string relative = RuntimeStore.NormalizeRelativePath(entry.FullName[FilesPrefix.Length..]);
            if (!byPath.TryGetValue(relative, out PayloadEntry? listed) || listed.Length != entry.Length)
                throw new InvalidDataException($"The update package is damaged ({relative} does not match its manifest). Ask for the updater file again.");
            packaged[relative] = entry;
        }

        // What is installed. Runtimes from launchers older than the updater have no version.json and cannot load updates.
        status.Report("Checking the installed launcher…");
        (string? launcherPath, int launcherApi, _) = RuntimeStore.ReadLauncherLocation();
        string components = RuntimeStore.ComponentsRoot;
        List<Installed> installs = FindInstalls(components);
        if (launcherApi == 0 || installs.Count == 0)
            throw new UpdateBlockedException(
                "No Anti Revival Launcher that supports updates was found on this PC.\n\n" +
                "Open the Anti Revival Launcher (version 3.0.0 or newer) once and close it again, then run this updater. " +
                "Older launchers (before 3.0.0) must be replaced by the new full launcher one time.");
        if (launcherApi < info.StubApi)
            throw new UpdateBlockedException(
                $"Update {info.Version} needs a newer Anti Revival Launcher file than the one on this PC. Download the full launcher {info.Version} once; your clubs and settings are kept.");
        Installed current = installs.OrderByDescending(install => install.Version).First();
        InstalledVersion = current.Version;
        if (current.Version > info.Version)
            return new UpdateResult(UpdateOutcome.AlreadyCurrent, $"A newer version ({current.Version}) is already installed. Nothing was changed.");

        string targetName = $"v{info.Version}-{manifestSha[..16].ToLowerInvariant()}";
        string target = Path.Combine(components, targetName);
        bool rebuild = false;
        if (current.Version == info.Version)
        {
            status.Report($"Version {info.Version} is installed; checking its files…");
            // The update's own folder, or the same version extracted by a full launcher (its .complete holds that
            // launcher's payload hash): either is fine while every file matches.
            foreach (Installed same in installs.Where(install => install.Version == info.Version).OrderByDescending(install => install.Directory == target))
            {
                string complete = (await File.ReadAllTextAsync(Path.Combine(same.Directory, RuntimeStore.CompleteName), cancellationToken)).Trim();
                if (!await RuntimeStore.VerifyAsync(same.Directory, complete, cancellationToken)) continue;
                // A rebuild of the same version (3.0.3 was rebuilt in place, 2026-10-17) has other files: only a copy holding
                // exactly this build's file list counts as installed; an intact older build of it is updated like any version.
                string installedManifest = Path.Combine(same.Directory, RuntimeStore.ManifestName);
                if (!string.Equals(await RuntimeStore.HashFileAsync(installedManifest, cancellationToken), manifestSha, StringComparison.OrdinalIgnoreCase))
                {
                    rebuild = true;
                    continue;
                }
                if (same.Directory == target && !string.Equals(RuntimeStore.ReadActive(), target, StringComparison.OrdinalIgnoreCase))
                    RuntimeStore.WriteActive(targetName, info.Version);
                return new UpdateResult(UpdateOutcome.AlreadyCurrent, $"Version {info.Version} is already installed and all its files are intact. Nothing was changed.");
            }
            status.Report(rebuild ? $"Installing the latest build of version {info.Version}…" : $"Version {info.Version} is damaged; repairing it…");
        }

        // Never replace files under a running launcher or service.
        List<string> running = RunningLauncherProcesses(components);
        if (running.Count > 0)
            throw new UpdateBlockedException(
                "Close the Anti Revival Launcher first (stop any Host or Join session, then close the window), then press Retry.\n\n" +
                "Still running: " + string.Join(", ", running.Distinct()));

        long needed = manifest.Sum(entry => entry.Length) + 64L * 1024 * 1024;
        DriveInfo drive = new(Path.GetPathRoot(Path.GetFullPath(components))!);
        if (drive.AvailableFreeSpace < needed)
            throw new UpdateBlockedException($"The update needs {needed / 1048576} MB free on drive {drive.Name}; {drive.AvailableFreeSpace / 1048576} MB are free. Free some space, then press Retry.");

        foreach (string leftover in Directory.EnumerateDirectories(components, ".update-staging-*")) TryDelete(leftover);

        // Build the new runtime beside the installed one.
        string staging = Path.Combine(components, ".update-staging-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        stagingCreated(staging);
        List<Installed> sources = [current, .. installs.Where(install => install != current).OrderByDescending(install => install.Version)];
        long total = manifest.Sum(entry => entry.Length), done = 0;
        int changed = 0;
        long reportedMb = -25;
        foreach (PayloadEntry item in manifest)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string relative = RuntimeStore.NormalizeRelativePath(item.Path);
            string output = RuntimeStore.FileIn(staging, item.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            if (packaged.TryGetValue(relative, out ZipArchiveEntry? entry))
            {
                status.Report($"Installing {relative}…");
                await using Stream source = entry.Open();
                if (!await CopyVerifiedAsync(source, output, item.Sha256, cancellationToken))
                    throw new InvalidDataException($"The update package is damaged ({relative} failed its integrity check). Ask for the updater file again.");
                changed++;
            }
            else
            {
                bool copied = false;
                foreach (Installed install in sources)
                {
                    string candidate = RuntimeStore.FileIn(install.Directory, item.Path);
                    if (!File.Exists(candidate) || new FileInfo(candidate).Length != item.Length) continue;
                    await using (FileStream source = new(candidate, FileMode.Open, FileAccess.Read, FileShare.Read, 131072, useAsync: true))
                        copied = await CopyVerifiedAsync(source, output, item.Sha256, cancellationToken);
                    if (copied) break;
                }
                if (!copied)
                    throw new UpdateBlockedException(
                        $"This update cannot be applied to the installed version {current.Version}: the file {relative} is missing or was changed. " +
                        (info.From.Length > 0 ? $"This updater upgrades versions {string.Join(", ", info.From)}. " : "") +
                        $"Download the full Anti Revival Launcher {info.Version} instead; your clubs and settings are kept.");
            }
            done += item.Length;
            fraction.Report(total == 0 ? 1 : 0.9 * done / total);
            if (done / 1048576 >= reportedMb + 25 || done == total) { reportedMb = done / 1048576; status.Report($"Preparing version {info.Version}… ({reportedMb} / {total / 1048576} MB)"); }
        }
        await File.WriteAllBytesAsync(Path.Combine(staging, RuntimeStore.ManifestName), manifestBytes, cancellationToken);
        await File.WriteAllTextAsync(Path.Combine(staging, RuntimeStore.CompleteName), manifestSha, cancellationToken);
        Log($"Staged {info.Version} from {current.Version} ({current.Directory}): {changed} changed files from the package, {manifest.Count - changed} unchanged files copied.");

        // Move into place. A folder of this version left by an earlier attempt is replaced only if it is damaged.
        status.Report("Checking the new version…");
        if (Directory.Exists(target))
        {
            if (await RuntimeStore.VerifyAsync(target, manifestSha, cancellationToken)) TryDelete(staging);
            else
            {
                Directory.Move(target, Path.Combine(components, ".update-invalid-" + Guid.NewGuid().ToString("N")));
                Directory.Move(staging, target);
            }
        }
        else Directory.Move(staging, target);
        if (!await RuntimeStore.VerifyAsync(target, manifestSha, cancellationToken,
                new Progress<(long Done, long Total)>(p => fraction.Report(0.9 + 0.1 * p.Done / Math.Max(1, p.Total)))))
            throw new InvalidDataException("The new version failed its final integrity check.");
        RuntimeVersion? written = RuntimeStore.ReadVersion(target);
        if (written is null || written.Version != info.Version)
            throw new InvalidDataException("The new version's version.json does not match the update.");

        // Switch, then read the switch back. If it did not take, put the previous pointer back.
        string? previous = RuntimeStore.ReadActive();
        RuntimeStore.WriteActive(targetName, info.Version);
        if (!string.Equals(RuntimeStore.ReadActive(), target, StringComparison.OrdinalIgnoreCase))
        {
            if (previous is not null) RuntimeStore.WriteActive(Path.GetFileName(previous), RuntimeStore.ReadVersion(previous)?.Version ?? new Version(0, 0));
            throw new IOException("The launcher could not be switched to the new version.");
        }
        fraction.Report(1);

        // Older update folders are caches; keep the new one and the one used before it (for going back by hand).
        foreach (string old in Directory.EnumerateDirectories(components, "v*"))
        {
            if (string.Equals(old, target, StringComparison.OrdinalIgnoreCase) || string.Equals(old, previous, StringComparison.OrdinalIgnoreCase)) continue;
            TryDelete(old);
        }
        foreach (string invalid in Directory.EnumerateDirectories(components, ".update-invalid-*")) TryDelete(invalid);

        return new UpdateResult(UpdateOutcome.Updated,
            (current.Version != info.Version ? $"Updated from {current.Version} to {info.Version}: {changed} changed files installed and all {manifest.Count} files verified. "
                : rebuild ? $"Updated version {info.Version} to its latest build: {changed} changed files installed and all {manifest.Count} files verified. "
                : $"Repaired version {info.Version}: {changed} files reinstalled and all {manifest.Count} files verified. ") +
            "Your clubs, squads, players, coins and settings were not touched.");
    }

    private static List<Installed> FindInstalls(string components)
    {
        List<Installed> installs = [];
        if (!Directory.Exists(components)) return installs;
        foreach (string directory in Directory.EnumerateDirectories(components))
        {
            if (Path.GetFileName(directory).StartsWith('.')) continue;
            if (!File.Exists(Path.Combine(directory, RuntimeStore.CompleteName)) || !File.Exists(Path.Combine(directory, RuntimeStore.ManifestName))) continue;
            if (RuntimeStore.ReadVersion(directory) is { } version) installs.Add(new Installed(directory, version.Version));
        }
        return installs;
    }

    private static async Task<bool> CopyVerifiedAsync(Stream source, string output, string sha256, CancellationToken cancellationToken)
    {
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using (FileStream target = new(output, FileMode.Create, FileAccess.Write, FileShare.None, 131072, useAsync: true))
        {
            byte[] buffer = new byte[131072];
            int read;
            while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
            {
                await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                hash.AppendData(buffer, 0, read);
            }
            await target.FlushAsync(cancellationToken);
        }
        if (string.Equals(Convert.ToHexString(hash.GetHashAndReset()), sha256, StringComparison.OrdinalIgnoreCase)) return true;
        File.Delete(output);
        return false;
    }

    /// <summary>Anti Revival launchers (any file name, any version) and any program started from the runtime folders.</summary>
    public static List<string> RunningLauncherProcesses(string components)
    {
        string root = Path.GetFullPath(components).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        // ANTIREVIVAL_ROOT is the updater's isolated test sandbox. In that mode, only block the
        // launcher registered in the sandbox (plus any process running from its components tree),
        // not an unrelated launcher window that happens to be open on the developer's desktop.
        string? sandboxLauncher = AppPaths.IsSandbox ? RuntimeStore.ReadLauncherLocation().Path : null;
        Dictionary<string, bool> isLauncher = new(StringComparer.OrdinalIgnoreCase);
        List<string> running = [];
        foreach (Process process in Process.GetProcesses())
        {
            using (process)
            {
                if (process.Id == Environment.ProcessId) continue;
                string? path;
                try { path = process.MainModule?.FileName; }
                catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException) { continue; }
                if (path is null) continue;
                if (path.StartsWith(root, StringComparison.OrdinalIgnoreCase)) { running.Add(Path.GetFileName(path)); continue; }
                if (AppPaths.IsSandbox && (sandboxLauncher is null ||
                    !string.Equals(path, sandboxLauncher, StringComparison.OrdinalIgnoreCase))) continue;
                if (!isLauncher.TryGetValue(path, out bool launcher))
                {
                    try { launcher = FileVersionInfo.GetVersionInfo(path).ProductName == "Anti Revival Launcher"; }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or FileNotFoundException) { launcher = false; }
                    isLauncher[path] = launcher;
                }
                if (launcher) running.Add(Path.GetFileName(path));
            }
        }
        return running;
    }

    private static void TryDelete(string directory)
    {
        try { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Log($"Could not remove {directory}: {error.Message}"); }
    }
}
