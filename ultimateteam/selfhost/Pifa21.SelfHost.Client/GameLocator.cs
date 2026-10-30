using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Pifa21.SelfHost.Launcher;

/// <summary>
/// Finds an installed FIFA21.exe so a player need not browse for it: Windows' uninstall entries (the EA app, Origin and
/// Steam each write one; observed for an EA app copy as "FIFA 21" with its InstallLocation), then Steam's libraries,
/// then the default install folders. Every candidate must exist on disk; nothing is found means the player browses.
/// </summary>
public static partial class GameLocator
{
    private const string Folder = "FIFA 21";

    [GeneratedRegex(@"(^|\s)FIFA 21$")] private static partial Regex NamePattern();
    [GeneratedRegex("\"path\"\\s+\"((?:[^\"\\\\]|\\\\.)*)\"")] private static partial Regex SteamPathPattern();

    public static string? Find()
    {
        if (!OperatingSystem.IsWindows()) return null;
        return Candidates().Select(folder => Path.Combine(folder, "FIFA21.exe")).FirstOrDefault(File.Exists);
    }

    /// <summary>Whether an uninstall entry's DisplayName is FIFA 21 itself ("FIFA 21", "EA SPORTS™ FIFA 21").</summary>
    public static bool IsFifa21(string? displayName) => displayName is not null && NamePattern().IsMatch(displayName.Trim());

    /// <summary>The library folders in Steam's steamapps\libraryfolders.vdf.</summary>
    public static IEnumerable<string> SteamLibraries(string vdf) =>
        SteamPathPattern().Matches(vdf).Select(match => match.Groups[1].Value.Replace(@"\\", @"\"));

    private static IEnumerable<string> Candidates()
    {
        if (!OperatingSystem.IsWindows()) yield break;
        foreach (var (hive, view) in new[] { (RegistryHive.LocalMachine, RegistryView.Registry64), (RegistryHive.LocalMachine, RegistryView.Registry32), (RegistryHive.CurrentUser, RegistryView.Default) })
        {
            foreach (var folder in UninstallFolders(hive, view)) yield return folder;
        }

        if (SteamFolder() is { } steam)
        {
            yield return Path.Combine(steam, "steamapps", "common", Folder);
            var vdf = Path.Combine(steam, "steamapps", "libraryfolders.vdf");
            string text;
            try { text = File.Exists(vdf) ? File.ReadAllText(vdf) : string.Empty; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { text = string.Empty; }
            foreach (var library in SteamLibraries(text)) yield return Path.Combine(library, "steamapps", "common", Folder);
        }

        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "EA Games", Folder);
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Origin Games", Folder);
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam", "steamapps", "common", Folder);
    }

    private static List<string> UninstallFolders(RegistryHive hive, RegistryView view)
    {
        var folders = new List<string>();
        if (!OperatingSystem.IsWindows()) return folders;
        try
        {
            using var root = RegistryKey.OpenBaseKey(hive, view);
            using var uninstall = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
            if (uninstall is null) return folders;
            foreach (var name in uninstall.GetSubKeyNames())
            {
                using var entry = uninstall.OpenSubKey(name);
                if (entry is not null && IsFifa21(entry.GetValue("DisplayName") as string) && entry.GetValue("InstallLocation") is string { Length: > 0 } location)
                    folders.Add(location.Trim().Trim('"'));
            }
        }
        catch (Exception error) when (error is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
        }
        return folders;
    }

    private static string? SteamFolder()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            return key?.GetValue("SteamPath") is string { Length: > 0 } path ? path.Replace('/', '\\') : null;
        }
        catch (Exception error) when (error is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }
}
