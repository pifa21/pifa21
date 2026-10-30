using System.Text.Json;
using System.Text.RegularExpressions;

namespace Pifa21.SelfHost.Launcher;

/// <summary>One command from runtime.json with its placeholders filled in.</summary>
public sealed record PlannedCommand(string File, IReadOnlyList<string> Arguments, bool SendsCode, string Ready, string Failed, int TimeoutSeconds);

/// <summary>The pack's start and cleanup commands.</summary>
public sealed record RuntimePlan(PlannedCommand Start, PlannedCommand? Cleanup);

/// <summary>
/// Reads the client pack's runtime.json under the shared launcher's rules: schema 1; powershell.exe (from
/// System32\WindowsPowerShell\v1.0) running a -File inside the pack, or a program inside the pack; never -Command or an
/// encoded command; only the {install}, {game}, {gameAddress} and {logs} placeholders; stdin empty or "code";
/// readySeconds clamped to 30-900 and a 60 second cleanup by default.
/// </summary>
public static partial class RuntimePlanReader
{
    private static readonly string[] ForbiddenSwitches = ["-command", "-c", "-encodedcommand", "-enc", "-ec", "-e"];
    private static readonly string[] Placeholders = ["install", "game", "gameAddress", "logs"];

    [GeneratedRegex(@"\{([^{}]*)\}")] private static partial Regex PlaceholderPattern();

    public static RuntimePlan Read(string installDir, JsonElement root, IReadOnlyDictionary<string, string> values, string systemRoot)
    {
        if (!root.TryGetProperty("schema", out var schema) || schema.ValueKind != JsonValueKind.Number || schema.GetInt32() != 1)
            throw new ContractException("runtime.json is not schema 1.");
        if (!root.TryGetProperty("command", out var command) || command.ValueKind != JsonValueKind.Object)
            throw new ContractException("runtime.json has no command.");
        var start = Plan(installDir, command, values, systemRoot, cleanup: false);
        var stop = root.TryGetProperty("cleanup", out var cleanup) && cleanup.ValueKind == JsonValueKind.Object
            ? Plan(installDir, cleanup, values, systemRoot, cleanup: true) : null;
        return new RuntimePlan(start, stop);
    }

    private static PlannedCommand Plan(string installDir, JsonElement node, IReadOnlyDictionary<string, string> values, string systemRoot, bool cleanup)
    {
        var file = ClientContract.Text(node, "file") ?? throw new ContractException("A runtime.json command has no file.");
        var arguments = node.TryGetProperty("args", out var args) && args.ValueKind == JsonValueKind.Array
            ? args.EnumerateArray().Select(arg => arg.ValueKind == JsonValueKind.String ? arg.GetString()! : throw new ContractException("A runtime.json argument is not text.")).ToList()
            : [];
        var filled = arguments.Select(argument => Fill(argument, values)).ToList();
        string executable;
        if (string.Equals(file, "powershell.exe", StringComparison.OrdinalIgnoreCase))
        {
            executable = Path.Combine(systemRoot, "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
            if (arguments.Any(argument => ForbiddenSwitches.Contains(argument.ToLowerInvariant())))
                throw new ContractException("runtime.json may not run PowerShell with -Command or an encoded command.");
            var fileSwitch = arguments.FindIndex(argument => string.Equals(argument, "-File", StringComparison.OrdinalIgnoreCase));
            if (fileSwitch < 0 || fileSwitch + 1 >= filled.Count || !Inside(installDir, filled[fileSwitch + 1]))
                throw new ContractException("runtime.json must run PowerShell with -File naming a script inside the client pack.");
        }
        else
        {
            executable = Fill(file, values);
            if (!Inside(installDir, executable)) throw new ContractException("runtime.json may only run powershell.exe or a program inside the client pack.");
        }
        var stdin = ClientContract.Text(node, "stdin") ?? string.Empty;
        if (stdin is not ("" or "code")) throw new ContractException("runtime.json stdin must be empty or \"code\".");
        var seconds = node.TryGetProperty("readySeconds", out var ready) && ready.ValueKind == JsonValueKind.Number && ready.TryGetInt32(out var value)
            ? Math.Clamp(value, 30, 900) : cleanup ? 60 : 300;
        return new PlannedCommand(executable, filled, stdin == "code", ClientContract.Text(node, "ready") ?? "[READY]",
            ClientContract.Text(node, "failed") ?? "[FAILED]", seconds);
    }

    private static string Fill(string text, IReadOnlyDictionary<string, string> values) =>
        PlaceholderPattern().Replace(text, match =>
        {
            var name = match.Groups[1].Value;
            if (!Placeholders.Contains(name)) throw new ContractException($"runtime.json uses the unknown placeholder {{{name}}}.");
            return values.TryGetValue(name, out var value) ? value : throw new ContractException($"No value for {{{name}}}.");
        });

    /// <summary>Whether <paramref name="path"/> is a file under <paramref name="folder"/> (after resolving any ..).</summary>
    public static bool Inside(string folder, string path)
    {
        // runtime.json is written for Windows; on any other host (the tests) its backslashes are separators too.
        if (!OperatingSystem.IsWindows()) path = path.Replace('\\', '/');
        var root = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(path);
        return full.StartsWith(root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }
}
