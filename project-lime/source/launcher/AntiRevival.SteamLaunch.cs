using System.Diagnostics;
using System.IO;
using System.Text;
using Microsoft.Win32;

namespace AntiRevival.Launcher;

/// <summary>
/// "Launch via Steam", adapted from the Odyssey 20 launcher (Services/SteamLauncher.cs). Steam starts the game, so the
/// overlay, controller configuration and playtime work; Anti Revival then patches and observes the running game exactly as
/// after a direct launch.
/// <list type="bullet">
/// <item>FIFA 20 was never sold on Steam: it is started through its Non-Steam Game shortcut (userdata\&lt;account&gt;\config\
/// shortcuts.vdf, the shortcut whose target is this FIFA20.exe) with steam://rungameid/&lt;shortcut id&gt;.</item>
/// <item>FIFA 21 is Steam app 1313860: a copy installed by Steam (under steamapps\common) is started with
/// steam://rungameid/1313860, which Steam hands to the EA app as for any Steam purchase; any other copy needs a Non-Steam
/// Game shortcut for its FIFA21.exe, as FIFA 20 does.</item>
/// </list>
/// </summary>
internal static class SteamLaunch
{
    public const uint Fifa21SteamAppId = 1313860;

    public sealed record Shortcut(string AppName, string Exe, uint AppId)
    {
        /// <summary>Steam's 64-bit game id for a Non-Steam Game shortcut: (appid &lt;&lt; 32) | 0x02000000.</summary>
        public ulong GameId => ((ulong)AppId << 32) | 0x02000000UL;
    }

    /// <summary>What Steam is asked to start, and how the launcher describes it.</summary>
    public sealed record Target(string Uri, string Description);

    public static string? SteamRoot()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            if (key?.GetValue("SteamPath") is string path && Directory.Exists(path)) return Path.GetFullPath(path.Replace('/', '\\'));
        }
        catch (Exception error) when (error is System.Security.SecurityException or IOException or UnauthorizedAccessException) { }
        foreach (string candidate in new[] { @"C:\Program Files (x86)\Steam", @"C:\Program Files\Steam" })
            if (Directory.Exists(candidate)) return candidate;
        return null;
    }

    public static bool IsSteamRunning() => Process.GetProcessesByName("steam").Length > 0;

    /// <summary>
    /// How Steam starts this game, or why it cannot: <paramref name="game"/> is 20 or 21, <paramref name="exe"/> the configured
    /// FIFA20.exe / FIFA21.exe. Nothing is started here.
    /// </summary>
    public static (Target? Target, string? Problem) Resolve(int game, string exe)
    {
        string name = game == 21 ? "FIFA 21" : "FIFA 20", file = game == 21 ? "FIFA21.exe" : "FIFA20.exe";
        if (SteamRoot() is null)
            return (null, $"Launch via Steam is on for {name}, but Steam is not installed on this PC. Install Steam, or switch Launch via Steam off for {name} under Advanced.");
        if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
            return (null, $"{file} was not found. Choose it under Advanced → Game files.");
        if (game == 21 && Normalize(exe).Contains(@"\steamapps\common\", StringComparison.Ordinal))
            return (new Target($"steam://rungameid/{Fifa21SteamAppId}", $"Steam's FIFA 21 (app {Fifa21SteamAppId}, handed to the EA app by Steam)"), null);
        Shortcut? shortcut = ReadShortcuts().FirstOrDefault(s => Normalize(s.Exe) == Normalize(exe));
        if (shortcut is null)
            return (null, $"Launch via Steam is on for {name}, but this {file} is not in Steam as a Non-Steam Game.\n" +
                          $"In Steam: Games → Add a Non-Steam Game to My Library → choose {exe}, then restart Steam once so it saves the shortcut. " +
                          $"Or switch Launch via Steam off for {name} under Advanced.");
        return (new Target($"steam://rungameid/{shortcut.GameId}", $"the Non-Steam Game shortcut '{shortcut.AppName}'"), null);
    }

    /// <summary>Asks Steam to start the target (Steam starts first when it is not running). Returns null or why it failed.</summary>
    public static string? Start(Target target)
    {
        try
        {
            Process.Start(new ProcessStartInfo(target.Uri) { UseShellExecute = true })?.Dispose();
            return null;
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return $"Windows could not hand {target.Uri} to Steam ({error.Message}). Check that Steam is installed and registered for steam:// links.";
        }
    }

    /// <summary>Every Non-Steam Game shortcut of every Steam account on this PC.</summary>
    public static List<Shortcut> ReadShortcuts()
    {
        var result = new List<Shortcut>();
        string? root = SteamRoot();
        string userdata = root is null ? "" : Path.Combine(root, "userdata");
        if (!Directory.Exists(userdata)) return result;
        foreach (string account in Directory.GetDirectories(userdata))
        {
            string file = Path.Combine(account, "config", "shortcuts.vdf");
            if (!File.Exists(file)) continue;
            try
            {
                byte[] bytes = File.ReadAllBytes(file);
                int position = 0;
                if (ReadMap(bytes, ref position).TryGetValue("shortcuts", out object? list) && list is Dictionary<string, object> shortcuts)
                {
                    foreach (Dictionary<string, object> entry in shortcuts.Values.OfType<Dictionary<string, object>>())
                    {
                        string name = Get<string>(entry, "AppName") ?? "", exe = Get<string>(entry, "Exe") ?? "";
                        uint appId = Get<uint?>(entry, "appid") ?? (Crc32(Encoding.UTF8.GetBytes(exe + name)) | 0x80000000u);
                        result.Add(new Shortcut(name, exe, appId));
                    }
                }
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException) { }
        }
        return result;
    }

    private static string Normalize(string path)
    {
        string trimmed = path.Trim().Trim('"');
        try { return Path.GetFullPath(trimmed).TrimEnd('\\').ToLowerInvariant(); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { return trimmed.ToLowerInvariant(); }
    }

    private static uint Crc32(byte[] bytes)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte value in bytes)
        {
            crc ^= value;
            for (int bit = 0; bit < 8; bit++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }
        return ~crc;
    }

    private static T? Get<T>(Dictionary<string, object> map, string key)
    {
        foreach (KeyValuePair<string, object> pair in map)
            if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase) && pair.Value is T value) return value;
        return default;
    }

    // Binary KeyValues: 0x00 nested map, 0x01 string, 0x02 int32, 0x07 uint64, 0x08 end of map.
    private static Dictionary<string, object> ReadMap(byte[] data, ref int position)
    {
        var map = new Dictionary<string, object>(StringComparer.Ordinal);
        while (position < data.Length)
        {
            byte type = data[position++];
            if (type == 0x08) return map;
            string key = ReadString(data, ref position);
            switch (type)
            {
                case 0x00: map[key] = ReadMap(data, ref position); break;
                case 0x01: map[key] = ReadString(data, ref position); break;
                case 0x02: map[key] = (uint?)BitConverter.ToUInt32(data, position); position += 4; break;
                case 0x07: position += 8; break;
                default: throw new InvalidDataException($"unsupported KeyValues type 0x{type:X2} at {position - 1}");
            }
        }
        return map;
    }

    private static string ReadString(byte[] data, ref int position)
    {
        int end = Array.IndexOf(data, (byte)0, position);
        if (end < 0) throw new InvalidDataException("unterminated string");
        string text = Encoding.UTF8.GetString(data, position, end - position);
        position = end + 1;
        return text;
    }
}
