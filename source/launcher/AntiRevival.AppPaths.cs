using System.IO;

namespace AntiRevival.Launcher;

/// <summary>
/// Per-user data folders. Everything lives under %LOCALAPPDATA%\AntiRevival. Builds released
/// before the rename used %LOCALAPPDATA%\Project21; <see cref="MigrateLegacyData"/> copies that
/// data once (the old folder is left untouched, so a downgrade still works).
/// FIFA 21 club databases are not here: they stay in %LOCALAPPDATA%\FIFA21LocalFUT (Local)
/// and in the FIFA 21 Online host folder below.
/// </summary>
internal static class AppPaths
{
    private static string LocalAppData => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    /// <summary>%LOCALAPPDATA%\AntiRevival, or ANTIREVIVAL_ROOT when set (a sandbox for testing the launcher and updater).</summary>
    public static string Root => Environment.GetEnvironmentVariable("ANTIREVIVAL_ROOT") is { Length: > 0 } sandbox
        ? Path.GetFullPath(sandbox) : Path.Combine(LocalAppData, "AntiRevival");
    public static string LegacyRoot => Path.Combine(LocalAppData, "Project21");

    /// <summary>A test sandbox (ANTIREVIVAL_ROOT): it must never change what the whole PC shares, such as the hosts file.</summary>
    public static bool IsSandbox => Environment.GetEnvironmentVariable("ANTIREVIVAL_ROOT") is { Length: > 0 };

    /// <summary>FIFA 21 Local settings, logs and the extracted runtime (LOCALFUT21_USER_CONFIG_ROOT overrides).</summary>
    public static string Fifa21Local => Path.Combine(Root, "LocalFUT");
    public static string Fifa20Online => Path.Combine(Root, "FIFA20Online");
    public static string Fifa21Online => Path.Combine(Root, "FIFA21Online");
    public static string BootstrapLogs => Path.Combine(Fifa21Local, "logs");

    private const string MigrationMarker = "migrated-from-project21.txt";

    public static void MigrateLegacyData()
    {
        try
        {
            if (!Directory.Exists(LegacyRoot) || File.Exists(Path.Combine(Root, MigrationMarker))) return;
            Directory.CreateDirectory(Root);
            // The extracted runtime ("components") is a cache and is re-extracted; everything else is copied.
            CopyIfMissing(Path.Combine(LegacyRoot, "LocalFUT"), Fifa21Local, skip: ["components"]);
            CopyIfMissing(Path.Combine(LegacyRoot, "FIFA20Online"), Fifa20Online, skip: []);
            File.WriteAllText(Path.Combine(Root, MigrationMarker),
                $"Settings were copied from {LegacyRoot} on {DateTimeOffset.Now:O}. That folder was not changed; " +
                "its 'LocalFUT\\components' cache can be deleted once this version works.\r\n");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // A failed copy must not stop the launcher; it starts with fresh settings instead.
        }
    }

    private static void CopyIfMissing(string source, string destination, string[] skip)
    {
        if (!Directory.Exists(source)) return;
        foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(source, file);
            string first = relative.Split(Path.DirectorySeparatorChar)[0];
            if (skip.Contains(first, StringComparer.OrdinalIgnoreCase) || first.StartsWith(".staging", StringComparison.OrdinalIgnoreCase)) continue;
            string target = Path.Combine(destination, relative);
            if (File.Exists(target)) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
    }
}
