using System.IO;

namespace AntiRevival.Launcher;

/// <summary>System helpers shared by the online managers (the FIFA 21 Local runtime checks were removed with Local Mode).</summary>
internal static class RuntimeCompatibility
{
    public static string GetWindowsPowerShellPath() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
}