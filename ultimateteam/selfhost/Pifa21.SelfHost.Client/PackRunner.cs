using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Pifa21.SelfHost.Launcher;

/// <summary>
/// Runs a runtime.json command the way the shared launcher does: the game code (when stdin is "code") is written once
/// with a newline and standard input closes; "[INFO] text" lines are progress; the ready line carries "(PID n)"; the
/// failed line ends the launch; past the time limit the command is ended. The code never reaches a command line or log.
/// </summary>
public static partial class PackRunner
{
    [GeneratedRegex(@"\(PID (\d+)\)")] private static partial Regex PidPattern();

    public static async Task<int?> RunAsync(PlannedCommand command, string workingDirectory, string? code,
        IReadOnlyDictionary<string, string> environment, Action<string> info, CancellationToken cancel)
    {
        var start = new ProcessStartInfo(command.File)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in command.Arguments) start.ArgumentList.Add(argument);
        foreach (var (name, value) in environment) start.Environment[name] = value;
        using var process = Process.Start(start) ?? throw new LaunchRefusedException($"{Path.GetFileName(command.File)} could not be started.");
        try
        {
            if (command.SendsCode && code is not null) await process.StandardInput.WriteLineAsync(code);
        }
        finally
        {
            process.StandardInput.Close();
        }
        var errors = process.StandardError.ReadToEndAsync(cancel);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(TimeSpan.FromSeconds(command.TimeoutSeconds));
        try
        {
            while (await process.StandardOutput.ReadLineAsync(limit.Token) is { } line)
            {
                if (line.StartsWith(command.Failed, StringComparison.Ordinal))
                    throw new LaunchRefusedException(ClientContract.OneLine(line[command.Failed.Length..], 300) is { Length: > 0 } reason ? reason : "the client pack failed");
                if (line.StartsWith(command.Ready, StringComparison.Ordinal))
                {
                    info(line);
                    var match = PidPattern().Match(line);
                    return match.Success ? int.Parse(match.Groups[1].Value) : null;
                }
                if (line.StartsWith("[INFO] ", StringComparison.Ordinal)) info(line["[INFO] ".Length..]);
            }
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            Stop(process);
            throw new LaunchRefusedException($"The client pack did not report ready within {command.TimeoutSeconds} seconds.");
        }
        catch
        {
            Stop(process);
            throw;
        }
        await process.WaitForExitAsync(CancellationToken.None);
        var stderr = ClientContract.OneLine(await errors, 300);
        throw new LaunchRefusedException($"The client pack exited ({process.ExitCode}) without reporting ready{(stderr is { Length: > 0 } ? ": " + stderr : ".")}");
    }

    /// <summary>Returns once neither FIFA21 nor FIFA21_Trial has run for three checks in a row.</summary>
    public static async Task WaitForGameExitAsync(CancellationToken cancel)
    {
        var absent = 0;
        while (absent < 3)
        {
            await Task.Delay(TimeSpan.FromSeconds(2), cancel);
            absent = GameRunning() ? 0 : absent + 1;
        }
    }

    public static bool GameRunning() => Process.GetProcessesByName("FIFA21").Concat(Process.GetProcessesByName("FIFA21_Trial")).Any();

    private static void Stop(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
    }
}
