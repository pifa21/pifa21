using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Pifa21.SelfHost.Launcher;

/// <summary>
/// EXPERIMENTAL, untested against a real FIFA 21: the client pack's direct launch (Start-PIFA21.ps1, -LaunchMethod
/// direct) done by this launcher itself, for Wine and Proton, where Windows PowerShell does not run. It uses the same pack
/// helpers in the same order, inside the same Wine prefix, so they reach FIFA's process:
///   start FIFA21.exe suspended, start the maths bridge, trust-patch (with the Origin bootstrap bypass), resume,
///   hand the code to the auth bridge, then print "[ROUTE] &lt;ip&gt;" for the Linux wrapper (linux/pifa21-play.sh) to
///   point spring18.gosredirector.ea.com at the server in /etc/hosts, which Wine resolves through.
/// After FIFA exits it prints "[UNROUTE]". Only a direct (non-EA-app, non-Steam) copy is supported. The anadius.cfg
/// username sync of the PowerShell script is not done here.
/// </summary>
[SupportedOSPlatform("windows")]
public static partial class WineLaunch
{
    private const string KnownMalformedHash = "E1022A950C08724E126493D60222CE763D510D1C6EBD308506860F019BC02763";
    private const long KnownBuildLength = 571958064;
    private const long KnownPatchOffset = 0xDBFD82;
    private static readonly byte[] KnownMalformedBytes = [0x66, 0xE9, 0x18, 0x01];

    [GeneratedRegex(@"\[SUCCESS\] Patched")] private static partial Regex PatchedPattern();
    [GeneratedRegex(@"\[(PATCHED|ALREADY)\].*GOS 2015 Certificate Authority")] private static partial Regex GosPattern();
    [GeneratedRegex(@"\[(PATCHED|ALREADY)\].*Origin client bootstrap bypass")] private static partial Regex OriginPattern();
    [GeneratedRegex(@"(?m)^\[(READY|ALREADY)\]")] private static partial Regex BridgeReadyPattern();

    public static async Task RunAsync(string installDir, string gamePath, string trustAnchors, string logs, LaunchGrant grant,
        string reportAuthority, Action<string> info, CancellationToken cancel)
    {
        var folder = Path.GetDirectoryName(gamePath)!;
        if (File.Exists(Path.Combine(folder, "__Installer", "installerdata.xml")) || folder.Contains(@"\steamapps\common\", StringComparison.OrdinalIgnoreCase))
            throw new LaunchRefusedException("Wine mode supports a direct copy only; this FIFA 21 is an EA app or Steam install.");
        if (Process.GetProcessesByName("FIFA21").Length > 0) throw new LaunchRefusedException("FIFA 21 is already running: close it and press Play again.");
        Preflight(gamePath);
        Directory.CreateDirectory(logs);

        info("Starting FIFA21.exe suspended (Wine direct launch)");
        var game = Native.StartSuspended(gamePath);
        Process? maths = null;
        try
        {
            maths = StartMathBridge(installDir, game.ProcessId, gamePath, Path.Combine(logs, "math-bridge.log"), reportAuthority, info);
            info("Patching FIFA's trust tables");
            var output = await TrustPatchAsync(installDir, game.ProcessId, trustAnchors, cancel);
            await File.WriteAllTextAsync(Path.Combine(logs, "trust-patch.log"), output, CancellationToken.None);
            if (!(PatchedPattern().IsMatch(output) && GosPattern().IsMatch(output) && OriginPattern().IsMatch(output)))
                throw new LaunchRefusedException($"The trust patch did not succeed; see {Path.Combine(logs, "trust-patch.log")}.");
            game.Resume();
            info("Trust tables patched; starting the auth bridge");
            await AuthBridgeAsync(installDir, game.ProcessId, gamePath, grant.Code, Path.Combine(logs, "auth-bridge.log"), cancel);
        }
        catch
        {
            game.Terminate();
            CloseInput(maths, null);
            throw;
        }
        Console.WriteLine($"[ROUTE] {grant.GameAddress}");
        CloseInput(maths, grant.Code);
        Console.WriteLine($"[READY] FIFA 21 (PID {game.ProcessId}) is patched; routing to {grant.GameAddress}");
        await PackRunner.WaitForGameExitAsync(cancel);
        Console.WriteLine("[UNROUTE]");
    }

    private static void Preflight(string path)
    {
        using var stream = File.OpenRead(path);
        if (Convert.ToHexString(SHA256.HashData(stream)) == KnownMalformedHash)
            throw new LaunchRefusedException("This FIFA21.exe matches the known malformed four-byte patch; repair the game first.");
        if (stream.Length != KnownBuildLength) return;
        stream.Seek(KnownPatchOffset, SeekOrigin.Begin);
        var bytes = new byte[4];
        if (stream.Read(bytes) == 4 && bytes.SequenceEqual(KnownMalformedBytes))
            throw new LaunchRefusedException("This FIFA21.exe contains the known malformed bytes at 0xDBFD82; repair the game first.");
    }

    private static async Task<string> TrustPatchAsync(string installDir, int pid, string trustAnchors, CancellationToken cancel)
    {
        var server = Path.Combine(installDir, "trust", "PIFA21-UltimateTeam-Server.exe");
        var deadline = DateTime.UtcNow.AddSeconds(60);
        var output = string.Empty;
        while (DateTime.UtcNow < deadline)
        {
            var start = Helper(server, installDir, "trust-patch", "--pid", pid.ToString(), "--trust-anchors", trustAnchors);
            start.RedirectStandardError = true;
            start.Environment["ULTIMATETEAM_CERTIFICATE_ROOT"] = Path.Combine(installDir, "trust");
            using var process = Process.Start(start)!;
            var errors = process.StandardError.ReadToEndAsync(cancel);
            output = await process.StandardOutput.ReadToEndAsync(cancel) + await errors;
            await process.WaitForExitAsync(cancel);
            if (PatchedPattern().IsMatch(output) && GosPattern().IsMatch(output) && OriginPattern().IsMatch(output)) return output;
            await Task.Delay(TimeSpan.FromSeconds(2), cancel);
        }
        return output;
    }

    private static async Task AuthBridgeAsync(string installDir, int pid, string gamePath, string code, string log, CancellationToken cancel)
    {
        var start = Helper(Path.Combine(installDir, "PIFA21-LocalAuthBridge.exe"), installDir,
            "--pid", pid.ToString(), "--game", gamePath, "--fut-code-stdin", "--hosted", "--log", log);
        start.RedirectStandardInput = true;
        using var process = Process.Start(start) ?? throw new LaunchRefusedException("The auth bridge could not be started.");
        process.BeginOutputReadLine();   // Drained, never parsed: its result is in its log.
        try { await process.StandardInput.WriteLineAsync(code); } finally { process.StandardInput.Close(); }
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(TimeSpan.FromSeconds(60));
        try { await process.WaitForExitAsync(limit.Token); }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            // Never killed: it may be completing or rolling back its in-memory change (Start-PIFA21.ps1 rule).
            throw new LaunchRefusedException($"The auth bridge did not finish within 60 seconds (PID {process.Id} left running). See {log}");
        }
        var text = File.Exists(log) ? await File.ReadAllTextAsync(log, cancel) : string.Empty;
        if (process.ExitCode != 0 || !BridgeReadyPattern().IsMatch(text))
            throw new LaunchRefusedException($"The auth bridge did not confirm readiness (exit {process.ExitCode}). See {log}");
    }

    /// <summary>Best-effort, as in the PowerShell script: a missing or failing maths bridge never stops the launch.</summary>
    private static Process? StartMathBridge(string installDir, int pid, string gamePath, string log, string reportAuthority, Action<string> info)
    {
        var helper = Path.Combine(installDir, "PIFA21-MathBridge.exe");
        var library = Path.Combine(installDir, "ucrt", "ucrtbase.dll");
        if (!File.Exists(helper) || !File.Exists(library))
        {
            info("Maths bridge: not in this client pack; pairing cannot use your maths group");
            return null;
        }
        var start = Helper(helper, installDir, "--pid", pid.ToString(), "--game", gamePath, "--dll", library, "--log", log,
            "--code-stdin", "--report", $"https://{reportAuthority}/client/launch/math");
        start.RedirectStandardInput = true;
        try
        {
            // Its standard output is drained so its own [READY] lines never mix with this launcher's.
            var process = Process.Start(start);
            process?.BeginOutputReadLine();
            return process;
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            info($"Maths bridge: not started ({error.Message})");
            return null;
        }
    }

    private static void CloseInput(Process? process, string? code)
    {
        if (process is null) return;
        try
        {
            if (code is not null && !process.HasExited) process.StandardInput.WriteLine(code);
        }
        catch (IOException) { }
        finally
        {
            try { process.StandardInput.Close(); } catch (IOException) { }
            process.Dispose();
        }
    }

    private static ProcessStartInfo Helper(string file, string workingDirectory, params string[] arguments)
    {
        if (!File.Exists(file)) throw new LaunchRefusedException($"{Path.GetFileName(file)} is not in this client pack.");
        var start = new ProcessStartInfo(file) { WorkingDirectory = workingDirectory, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        return start;
    }
}
