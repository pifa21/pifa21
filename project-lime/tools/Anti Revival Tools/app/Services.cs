using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AntiRevival.Tools;

/// <summary>Where things are: the project lime checkout (the app sits in its root, or runs from tools/Anti Revival Tools/app).</summary>
public static class Paths
{
    public static readonly string Root = FindRoot();
    public static string Backend => Path.Combine(Root, "tools", "Anti Revival Tools", "backend");
    public static readonly string User = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    public static string SshKey => Path.Combine(User, ".ssh", "antirevival_vps");
    public const string Server = "20.217.82.57";
    public const string SshTarget = "azureuser@" + Server;

    private static string FindRoot()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
        {
            for (var dir = new DirectoryInfo(start); dir != null; dir = dir.Parent)
            {
                if (Directory.Exists(Path.Combine(dir.FullName, "source", "fifa21-server-src"))
                    && Directory.Exists(Path.Combine(dir.FullName, "tools", "Anti Revival Tools", "backend")))
                    return dir.FullName;
            }
        }
        return @"D:\claude fut 20\project lime";
    }
}

/// <summary>Runs programs without a console window.</summary>
public static class Proc
{
    public static ProcessStartInfo Info(string file, IEnumerable<string> args, string? cwd = null)
    {
        var info = new ProcessStartInfo(file)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8, WorkingDirectory = cwd ?? Paths.Root,
        };
        foreach (var a in args) info.ArgumentList.Add(a);
        info.Environment["PYTHONIOENCODING"] = "utf-8";
        info.Environment["PYTHONWARNINGS"] = "ignore";
        return info;
    }

    public static async Task<(int Code, string Out, string Err)> RunAsync(string file, IEnumerable<string> args, string? input = null,
        string? cwd = null, CancellationToken token = default)
    {
        var info = Info(file, args, cwd);
        info.RedirectStandardInput = input != null;
        using var p = Process.Start(info) ?? throw new InvalidOperationException($"{file} did not start");
        if (input != null)
        {
            await p.StandardInput.WriteAsync(input);
            p.StandardInput.Close();
        }
        var o = p.StandardOutput.ReadToEndAsync(token);
        var e = p.StandardError.ReadToEndAsync(token);
        await p.WaitForExitAsync(token);
        return (p.ExitCode, await o, await e);
    }

    /// <summary>A long job: every line goes to <paramref name="line"/>; returns the exit code.</summary>
    public static async Task<int> StreamAsync(string file, IEnumerable<string> args, Action<string> line, string? cwd = null)
    {
        var info = Info(file, args, cwd);
        using var p = new Process { StartInfo = info, EnableRaisingEvents = true };
        p.OutputDataReceived += (_, e) => { if (e.Data != null) line(e.Data); };
        p.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) line(e.Data); };
        p.Start();
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        await p.WaitForExitAsync();
        return p.ExitCode;
    }
}

/// <summary>The Python backend (backend/backend.py): one long-running process, JSON requests and replies by line.</summary>
public sealed class Backend : IDisposable
{
    public static readonly Backend Instance = new();
    private Process? _process;
    private int _next;
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonObject>> _waiting = new();
    private readonly SemaphoreSlim _write = new(1, 1);
    private Task? _starting;
    public string LastError { get; private set; } = "";

    public Task StartAsync() => _starting ??= StartCoreAsync();

    private async Task StartCoreAsync()
    {
        var ready = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        _waiting[0] = ready;
        var info = Proc.Info("py", ["-3.14", "-X", "utf8", Path.Combine(Paths.Backend, "backend.py")], Paths.Backend);
        info.RedirectStandardInput = true;
        info.Environment["ANTIREVIVAL_PROJECT"] = Paths.Root;
        _process = new Process { StartInfo = info, EnableRaisingEvents = true };
        _process.OutputDataReceived += (_, e) => Receive(e.Data);
        _process.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) LastError = e.Data; };
        _process.Exited += (_, _) =>
        {
            foreach (var (_, waiter) in _waiting) waiter.TrySetException(new InvalidOperationException("The card engine stopped: " + LastError));
            _waiting.Clear();
            _starting = null;
        };
        if (!_process.Start()) throw new InvalidOperationException("Python 3.14 (py -3.14) could not be started.");
        _process.StandardInput.AutoFlush = true;
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();
        var done = await Task.WhenAny(ready.Task, Task.Delay(TimeSpan.FromMinutes(2)));
        if (done != ready.Task) throw new TimeoutException("The card engine did not start: " + LastError);
        await ready.Task;
    }

    private void Receive(string? line)
    {
        if (string.IsNullOrWhiteSpace(line) || !line.StartsWith('{')) return;
        try
        {
            var reply = JsonNode.Parse(line)!.AsObject();
            var id = reply["id"]?.GetValue<int>() ?? -1;
            if (_waiting.TryRemove(id, out var waiter)) waiter.TrySetResult(reply);
        }
        catch (JsonException) { }
    }

    public async Task<JsonObject> CallAsync(string cmd, JsonObject? args = null)
    {
        await StartAsync();
        var id = Interlocked.Increment(ref _next);
        var request = args?.DeepClone().AsObject() ?? new JsonObject();
        request["id"] = id;
        request["cmd"] = cmd;
        var waiter = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        _waiting[id] = waiter;
        await _write.WaitAsync();
        try { await _process!.StandardInput.WriteLineAsync(request.ToJsonString()); }
        finally { _write.Release(); }
        var reply = await waiter.Task;
        if (reply["ok"]?.GetValue<bool>() != true)
            throw new InvalidOperationException(reply["error"]?.GetValue<string>() ?? "failed");
        return reply;
    }

    /// <summary>A pipeline (backend/pipelines.py card|design|publish) with its spec; lines stream to <paramref name="line"/>.</summary>
    public static async Task<JsonObject> PipelineAsync(string job, JsonObject spec, Action<string> line)
    {
        var file = Path.Combine(Path.GetTempPath(), $"ar-{job}-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(file, spec.ToJsonString());
        JsonObject? result = null;
        try
        {
            await Proc.StreamAsync("py", ["-3.14", "-X", "utf8", Path.Combine(Paths.Backend, "pipelines.py"), job, file], text =>
            {
                if (text.StartsWith("RESULT ")) result = JsonNode.Parse(text[7..])!.AsObject();
                else line(text);
            }, Paths.Backend);
        }
        finally { File.Delete(file); }
        return result ?? new JsonObject { ["ok"] = false, ["error"] = "The job stopped without a result." };
    }

    public void Dispose()
    {
        try
        {
            if (_process is { HasExited: false })
            {
                _process.StandardInput.WriteLine("{\"cmd\":\"quit\"}");
                if (!_process.WaitForExit(1500)) _process.Kill();
            }
        }
        catch (InvalidOperationException) { }
    }
}

/// <summary>The Anti Revival VPS through the owner's SSH key (BatchMode: never a password prompt).</summary>
public static class Remote
{
    private static readonly List<Process> Tunnels = [];

    private static List<string> Args(params string[] extra) =>
        ["-i", Paths.SshKey, "-o", "BatchMode=yes", "-o", "ConnectTimeout=20", "-o", "ServerAliveInterval=15", .. extra];

    public static bool HasKey => File.Exists(Paths.SshKey);

    public static async Task<string> RunAsync(string command, string? input = null)
    {
        if (!HasKey) throw new InvalidOperationException($"The server's SSH key is missing ({Paths.SshKey}).");
        var (code, output, error) = await Proc.RunAsync("ssh", [.. Args(Paths.SshTarget), command], input);
        // The link to the VPS drops now and then (ssh exits 255 or -1 before running anything): try twice more.
        for (var attempt = 0; attempt < 2 && (code == 255 || code < 0) && string.IsNullOrWhiteSpace(output); attempt++)
        {
            await Task.Delay(2500 * (attempt + 1));
            (code, output, error) = await Proc.RunAsync("ssh", [.. Args(Paths.SshTarget), command], input);
        }
        if (code != 0 && string.IsNullOrWhiteSpace(output))
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(error) ? $"ssh failed ({code})" : error.Trim());
        return output;
    }

    /// <summary>antirevival-accounts on the VPS (deploy/linux/antirevival-accounts.py): one JSON document.</summary>
    public static async Task<JsonObject> AccountsAsync(params string[] args)
    {
        var quoted = string.Join(' ', args.Select(a => "'" + a.Replace("'", "") + "'"));
        var output = await RunAsync("sudo /usr/local/sbin/antirevival-accounts " + quoted);
        var json = JsonNode.Parse(output.Trim().Split('\n')[^1])!.AsObject();
        if (json["ok"]?.GetValue<bool>() != true) throw new InvalidOperationException(json["error"]?.GetValue<string>() ?? "failed");
        return json;
    }

    /// <summary>
    /// The Anti Grind hub's admin API on the VPS (deploy/linux/install-hub.sh: <c>antigrind-hub admin METHOD PATH</c>, its token
    /// stays on the VPS). The body goes through stdin, never the command line.
    /// </summary>
    public static async Task<JsonObject> HubAsync(string method, string path, JsonObject? body = null)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(path, "^/admin/[A-Za-z0-9/_?=&-]*$")) throw new ArgumentException("bad hub path", nameof(path));
        var output = await RunAsync($"sudo /usr/local/sbin/antigrind-hub admin {method} '{path}'", body?.ToJsonString() ?? "");
        var json = JsonNode.Parse(output.Trim().Split('\n')[^1]) as JsonObject ?? throw new InvalidOperationException("The hub gave no answer.");
        if (json["error"] is JsonNode error) throw new InvalidOperationException(error.ToString());
        return json;
    }

    /// <summary>Sets one hub setting on the VPS (a secret travels through stdin only) and restarts the hub.</summary>
    public static async Task HubSetAsync(string name, string value, bool secret)
    {
        var output = secret ? await RunAsync($"sudo /usr/local/sbin/antigrind-hub set-secret {name}", value)
                            : await RunAsync($"sudo /usr/local/sbin/antigrind-hub set {name} '{value.Replace("'", "")}'");
        if (!output.Contains("\"ok\": true")) throw new InvalidOperationException(output.Trim());
    }

    /// <summary>Forwards a loopback port of the VPS (an Admin Panel) to this PC while the app runs.</summary>
    public static async Task<bool> TunnelAsync(int port)
    {
        if (Tunnels.Any(t => !t.HasExited && t.StartInfo.ArgumentList.Contains($"{port}:127.0.0.1:{port}"))) return true;
        var info = Proc.Info("ssh", [.. Args("-o", "ExitOnForwardFailure=yes", "-N", "-L", $"{port}:127.0.0.1:{port}", Paths.SshTarget)]);
        var process = Process.Start(info)!;
        Tunnels.Add(process);
        for (var i = 0; i < 40; i++)
        {
            await Task.Delay(250);
            if (process.HasExited) return false;
            try
            {
                using var client = new System.Net.Sockets.TcpClient();
                await client.ConnectAsync("127.0.0.1", port);
                return true;
            }
            catch (System.Net.Sockets.SocketException) { }
        }
        return !process.HasExited;
    }

    public static void CloseTunnels()
    {
        foreach (var t in Tunnels.Where(t => !t.HasExited)) t.Kill();
    }

    public static void OpenUrl(string url) => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
}

public static class Json
{
    public static string S(this JsonNode? node, string key, string fallback = "") =>
        node?[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : node?[key]?.ToString() ?? fallback;

    public static long L(this JsonNode? node, string key) =>
        node?[key] is JsonValue v ? (v.TryGetValue<long>(out var l) ? l : v.TryGetValue<double>(out var d) ? (long)d : long.TryParse(v.ToString(), out var p) ? p : 0) : 0;

    public static string When(string? iso)
    {
        if (string.IsNullOrEmpty(iso) || !DateTimeOffset.TryParse(iso, out var t)) return "never";
        var ago = DateTimeOffset.Now - t;
        var rel = ago.TotalMinutes < 1 ? "just now" : ago.TotalHours < 1 ? $"{(int)ago.TotalMinutes} min ago" :
            ago.TotalDays < 1 ? $"{(int)ago.TotalHours} h ago" : ago.TotalDays < 30 ? $"{(int)ago.TotalDays} d ago" : "";
        return $"{t.ToLocalTime():d MMM yyyy, HH:mm}" + (rel.Length > 0 ? $"  ·  {rel}" : "");
    }
}
