using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace AntiRevival.Launcher;

/// <summary>One file of a runtime, as listed in its payload-manifest.json.</summary>
internal sealed record PayloadEntry(string Path, long Length, string Sha256);

/// <summary>A runtime's version.json: its release version and the launcher-exe API it needs.</summary>
internal sealed record RuntimeVersion(Version Version, int StubApi);

/// <summary>
/// The installed runtimes in %LOCALAPPDATA%\AntiRevival\LocalFUT\components, shared by the launcher exe and the updater.
/// Each runtime is one folder holding exactly the files of its payload-manifest.json (Python, the FIFA 20/21 services and
/// the launcher's app library), a version.json, and a .complete marker written last. Nothing a player creates is ever
/// stored here: clubs, squads, coins and settings live in the FIFA21Online/FIFA20Online folders and are never touched.
/// <list type="bullet">
/// <item>The launcher exe extracts its bundled runtime into a folder named after the payload's SHA-256.</item>
/// <item>The updater builds a newer runtime into <c>v&lt;version&gt;-&lt;manifest hash&gt;</c> and then points
/// <c>active.json</c> at it, in one atomic file replace; until then the previous runtime stays the one in use.</item>
/// <item>The launcher exe runs the active runtime when it is newer than its own bundled one, its version.json asks for
/// no newer launcher API than <see cref="StubApi"/>, and every file still matches its SHA-256. Otherwise it runs its
/// bundled runtime, so a damaged update can never stop the launcher from starting.</item>
/// </list>
/// </summary>
internal static class RuntimeStore
{
    public const string ManifestName = "payload-manifest.json";
    public const string VersionName = "version.json";
    public const string CompleteName = ".complete";
    public const string ActiveName = "active.json";
    public const string PreviousActiveName = "active.previous.json";
    public const string LauncherLocationName = "launcher-location.json";
    /// <summary>The app library inside each runtime; the launcher exe loads its main window from it.</summary>
    public const string AppLibraryPath = "launcher/AntiRevival.Launcher.App.dll";
    public const string EntryTypeName = "AntiRevival.Launcher.LauncherEntry";

    /// <summary>
    /// The contract between the launcher exe and the app library: <c>LauncherEntry.CreateMainWindow(string runtimeRoot)</c>
    /// returning a Window. Raise it only when that contract changes; players then need the new launcher exe once.
    /// </summary>
    public const int StubApi = 1;

    public static string ComponentsRoot => Path.Combine(AppPaths.Fifa21Local, "components");

    public static string NormalizeRelativePath(string path)
    {
        string normalized = path.Replace('\\', '/');
        if (Path.IsPathRooted(normalized) || normalized.Split('/').Any(part => part is "" or "." or ".."))
            throw new InvalidDataException("The runtime contains an unsafe path.");
        return normalized.Replace('/', Path.DirectorySeparatorChar);
    }

    /// <summary>The full path of a manifest entry inside a runtime folder, refusing any path that leaves it.</summary>
    public static string FileIn(string directory, string relativePath)
    {
        string root = Path.GetFullPath(directory);
        string path = Path.GetFullPath(Path.Combine(root, NormalizeRelativePath(relativePath)));
        if (!path.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The runtime contains an unsafe path.");
        return path;
    }

    public static List<PayloadEntry> ParseManifest(string json)
    {
        List<PayloadEntry>? entries = JsonSerializer.Deserialize<List<PayloadEntry>>(json.TrimStart('﻿'));
        if (entries is null || entries.Count == 0) throw new InvalidDataException("The runtime manifest is empty or invalid.");
        foreach (PayloadEntry entry in entries) NormalizeRelativePath(entry.Path);
        if (entries.Select(entry => NormalizeRelativePath(entry.Path)).Distinct(StringComparer.OrdinalIgnoreCase).Count() != entries.Count)
            throw new InvalidDataException("The runtime manifest lists a file twice.");
        return entries;
    }

    public static RuntimeVersion? ParseVersion(string json)
    {
        try
        {
            JsonNode? node = JsonNode.Parse(json.TrimStart('﻿'));
            string? text = node?["version"]?.GetValue<string>();
            int api = node?["stubApi"]?.GetValue<int>() ?? 0;
            return text is not null && Version.TryParse(text, out Version? version) && api > 0 ? new RuntimeVersion(version, api) : null;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException) { return null; }
    }

    /// <summary>The version.json of a runtime folder, or null when it has none (runtimes from before the updater).</summary>
    public static RuntimeVersion? ReadVersion(string directory)
    {
        try
        {
            string path = Path.Combine(directory, VersionName);
            return File.Exists(path) ? ParseVersion(File.ReadAllText(path)) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    public static async Task<string> HashFileAsync(string path, CancellationToken cancellationToken)
    {
        await using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 131072, useAsync: true);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken));
    }

    /// <summary>
    /// True when the folder is a complete runtime: its .complete marker holds <paramref name="expectedComplete"/> (by default
    /// the SHA-256 of its manifest), and every file of the manifest exists with the listed length and SHA-256.
    /// </summary>
    public static async Task<bool> VerifyAsync(string directory, string? expectedComplete, CancellationToken cancellationToken,
        IProgress<(long Done, long Total)>? progress = null, bool hashFiles = true)
    {
        try
        {
            string completePath = Path.Combine(directory, CompleteName);
            string manifestPath = Path.Combine(directory, ManifestName);
            if (!File.Exists(completePath) || !File.Exists(manifestPath)) return false;
            expectedComplete ??= await HashFileAsync(manifestPath, cancellationToken);
            if (!string.Equals((await File.ReadAllTextAsync(completePath, cancellationToken)).Trim(), expectedComplete, StringComparison.OrdinalIgnoreCase))
                return false;
            List<PayloadEntry> files = ParseManifest(await File.ReadAllTextAsync(manifestPath, cancellationToken));
            long total = files.Sum(file => file.Length), done = 0;
            foreach (PayloadEntry item in files)
            {
                string path = FileIn(directory, item.Path);
                if (!File.Exists(path) || new FileInfo(path).Length != item.Length) return false;
                if (hashFiles && !string.Equals(await HashFileAsync(path, cancellationToken), item.Sha256, StringComparison.OrdinalIgnoreCase)) return false;
                done += item.Length;
                progress?.Report((done, total));
            }
            return true;
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException or InvalidDataException)
        {
            return false;
        }
    }

    /// <summary>The runtime folder named by active.json, or null. The name must be a plain folder name inside components.</summary>
    public static string? ReadActive()
    {
        try
        {
            string path = Path.Combine(ComponentsRoot, ActiveName);
            if (!File.Exists(path)) return null;
            string? name = JsonNode.Parse(File.ReadAllText(path))?["directory"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(name) || name.StartsWith('.') || name.IndexOfAny([.. Path.GetInvalidFileNameChars(), '/', '\\']) >= 0) return null;
            string directory = Path.Combine(ComponentsRoot, name);
            return Directory.Exists(directory) ? directory : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { return null; }
    }

    /// <summary>
    /// Points active.json at a runtime folder. The new pointer is written to a temporary file and swapped in with one
    /// replace, so a crash leaves either the old pointer or the new one, never a partial file. The old one is kept as
    /// active.previous.json.
    /// </summary>
    public static void WriteActive(string directoryName, Version version)
    {
        string path = Path.Combine(ComponentsRoot, ActiveName);
        string temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
        JsonObject pointer = new()
        {
            ["directory"] = directoryName,
            ["version"] = version.ToString(),
            ["updated"] = DateTimeOffset.Now.ToString("O"),
        };
        File.WriteAllText(temporary, pointer.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        using (FileStream flush = new(temporary, FileMode.Open, FileAccess.ReadWrite)) flush.Flush(flushToDisk: true);
        if (File.Exists(path)) File.Replace(temporary, path, Path.Combine(ComponentsRoot, PreviousActiveName), ignoreMetadataErrors: true);
        else File.Move(temporary, path);
    }

    /// <summary>Where the launcher exe that ran last lives and which launcher API it has (written by the exe on start).</summary>
    public static (string? Path, int StubApi, Version? Version) ReadLauncherLocation()
    {
        try
        {
            string file = Path.Combine(AppPaths.Fifa21Local, LauncherLocationName);
            if (!File.Exists(file)) return (null, 0, null);
            JsonNode? node = JsonNode.Parse(File.ReadAllText(file));
            string? path = node?["path"]?.GetValue<string>();
            int api = node?["stubApi"]?.GetValue<int>() ?? 0;
            Version.TryParse(node?["version"]?.GetValue<string>(), out Version? version);
            return (path, api, version);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { return (null, 0, null); }
    }

    public static void WriteLauncherLocation(string exePath, Version? bundledVersion)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.Fifa21Local);
            JsonObject node = new() { ["path"] = exePath, ["stubApi"] = StubApi, ["version"] = bundledVersion?.ToString() };
            string file = Path.Combine(AppPaths.Fifa21Local, LauncherLocationName);
            string temporary = file + ".tmp-" + Environment.ProcessId;
            File.WriteAllText(temporary, node.ToJsonString());
            File.Move(temporary, file, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
