using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AntiRevival.Launcher;

/// <summary>
/// FIFA 21 Online (no VPS): Host mode runs the bundled Aurora 21 C# server, its TLS redirector and a
/// private PostgreSQL cluster on this PC, bound to the chosen LAN address. Guest mode forwards
/// FIFA 21's loopback endpoints to the Host and proves a real club session through them.
/// Identity is the server's peer-IP mode: one club per Guest address. The game's own launch is not
/// performed: FIFA 21 only accepts the redirector after an in-memory trust/auth patch.
/// </summary>
internal sealed partial class Fifa21OnlineManager : IDisposable
{
    public const string FirewallGroup = "Anti Revival FIFA 21 Host";
    public const int RelayPortStart = 31000, RelayPortEnd = 31019;   // 10 matches; small enough to forward with UPnP

    /// <summary>Game-facing TCP services FIFA 21 reaches through 127.0.0.1 (redirector → Blaze, hosts-file FUT/EASW/SSF, QoS discovery).</summary>
    public static readonly (string Name, int Port)[] TcpServices =
        [("TLS redirector", 42230), ("Blaze", 44321), ("FUT HTTP", 8090), ("EASW", 42232), ("SSF", 10853), ("QoS HTTP", 17502)];
    public const int QosUdpPort = 17502;

    /// <summary>
    /// Same-PC guest (a second launcher joining the host on this PC): the host's server also listens on this loopback
    /// address, and the guest's game reaches it from <see cref="SamePcGuestSource"/>, so the server's peer-IP identity
    /// gives it its own player. Loopback only; nothing new is reachable from the network.
    /// </summary>
    public static readonly IPAddress SamePcServerAddress = IPAddress.Parse("127.0.0.2"), SamePcGuestSource = IPAddress.Parse("127.0.0.3");

    public static readonly HostFirewall.Rule[] FirewallRules =
    [
        new("services", "TCP", "42230,44321,8090,42232,10853,17502"),
        new("QoS", "UDP", "17502"),
        new("gameplay relay", "UDP", $"{RelayPortStart}-{RelayPortEnd}"),
    ];

    public const string GameLaunchBlocker =
        "FIFA 21 only connects to the community server after AntiRevival21-LocalAuthBridge writes a build-specific trust and " +
        "auth patch into the running FIFA21.exe (the same mechanism FIFA 21 Local already uses on this PC). Extending that " +
        "patch to online play is a game-protection bypass, so Anti Grind does not do it. Hosting, the Guest connection and " +
        "the club session work and are verified here, but FIFA 21 itself cannot join them without an authorized, " +
        "game-supported way to trust the host.";

    public const string IdentityNote =
        "Identity is the server's peer-IP mode: the host gives each Guest PC its own club based on the address it connects from. " +
        "There is no password, so only use it on a LAN you trust.";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string runtimeRoot;
    private readonly ChildProcessJob job = new();
    private readonly object logLock = new();
    private Process? serverProcess;
    private Process? redirectorProcess;
    private PortForwarder? forwarder;
    private bool hostStopRequested;

    public Fifa21OnlineManager(string runtimeRoot)
    {
        this.runtimeRoot = runtimeRoot;
        Directory.CreateDirectory(LogsRoot);
        // The VPS launcher always knows its server, so the Overview can be read before Play.
        if (VpsEdition.Enabled && VpsEdition.Code(true) is { Length: > 0 } code)
        {
            try { if (ParseInvite(code) is ({ Count: > 0 } hosts, _, { } token)) overviewEndpoint = (hosts[0], token, null); }
            catch (FormatException) { }
        }
    }

    public event Action? StateChanged;

    private string DataRoot => AppPaths.Fifa21Online;
    public string LogsRoot => Path.Combine(DataRoot, "logs");
    public string ActivityLogPath => Path.Combine(LogsRoot, "fifa21-online.log");
    private string HostHome => Path.Combine(DataRoot, "host");
    private string SettingsPath => Path.Combine(DataRoot, "settings.json");
    // The single-file server published from fifa21-server-src (3.0.48: the stale multi-file server-runtime copy of 3.0.43 is gone).
    private string ServerExe => Path.Combine(runtimeRoot, "fifa21-online", "AntiRevival21-UltimateTeam-Server.exe");
    private string HostPidPath => Path.Combine(HostHome, "host.pid.json");

    public HostState HostState { get; private set; } = HostState.Stopped;
    public string HostStatusDetail { get; private set; } = "Not hosting.";
    public string HostAddress { get; private set; } = "";
    public IReadOnlyList<ServiceCheck> HostChecks { get; private set; } = [];
    public bool IsHostRunning => serverProcess is { HasExited: false };

    public GuestState GuestState { get; private set; } = GuestState.Disconnected;
    public string GuestStatusDetail { get; private set; } = "Not connected.";
    public IReadOnlyList<ServiceCheck> GuestChecks { get; private set; } = [];
    public string GuestHost { get; private set; } = "";
    public bool IsGuestConnected => forwarder is not null || samePcHost is not null;
    /// <summary>The host address while this launcher is a same-PC guest of another launcher's host (no forwarder of its own).</summary>
    private string? samePcHost;
    public bool IsSamePcGuest => samePcHost is not null;
    /// <summary>Raised when something on this PC (the game) opens a local FIFA 21 endpoint (port).</summary>
    public Action<int>? ForwardConnected { get; set; }

    // ------------------------------------------------------------------ settings

    public JsonObject LoadSettings()
    {
        try
        {
            if (File.Exists(SettingsPath) && JsonNode.Parse(File.ReadAllText(SettingsPath)) is JsonObject settings) return settings;
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
        {
            Log("Settings could not be read and defaults were used: " + error.Message);
        }
        return new JsonObject();
    }

    public void SaveSettings(Action<JsonObject> change)
    {
        JsonObject settings = LoadSettings();
        change(settings);
        Directory.CreateDirectory(DataRoot);
        string temporary = SettingsPath + ".tmp";
        File.WriteAllText(temporary, settings.ToJsonString(JsonOptions));
        File.Move(temporary, SettingsPath, overwrite: true);
    }

    public IReadOnlyList<string> LoadSavedHosts() =>
        (LoadSettings()["savedHosts"] as JsonArray ?? []).Select(node => node?.GetValue<string>() ?? "")
            .Where(value => IPAddress.TryParse(value, out _)).ToList();

    public void SaveHost(string address) => SaveSettings(settings =>
    {
        var hosts = LoadSavedHosts().Where(item => item != address).Prepend(address).Take(10);
        settings["savedHosts"] = new JsonArray(hosts.Select(item => (JsonNode)item).ToArray());
        settings["lastGuestHost"] = address;
    });

    public void ForgetHost(string address) => SaveSettings(settings =>
        settings["savedHosts"] = new JsonArray(LoadSavedHosts().Where(item => item != address).Select(item => (JsonNode)item).ToArray()));

    public static string ValidateHostAddress(string text)
    {
        text = (text ?? "").Trim();
        if (!IPAddress.TryParse(text, out IPAddress? address) || address.AddressFamily != AddressFamily.InterNetwork || text.Count(c => c == '.') != 3)
            throw new FormatException("Enter the Host's IPv4 address, for example 192.168.1.20.");
        byte[] b = address.GetAddressBytes();
        if (IPAddress.IsLoopback(address) || b[0] == 0 || b[0] >= 224)
            throw new FormatException("Use the Host's LAN address, not a loopback, multicast or reserved address.");
        return address.ToString();
    }

    // ------------------------------------------------------------------ host

    private Dictionary<string, string> ServerEnvironment() => new()
    {
        ["ULTIMATETEAM_RUNTIME_ROOT"] = Path.Combine(HostHome, "runtime"),
        ["ULTIMATETEAM21_USER_CONFIG_ROOT"] = Path.Combine(HostHome, "config"),
        ["ULTIMATETEAM_CERTIFICATE_ROOT"] = HostHome,
        ["ULTIMATETEAM_DATA_ROOT"] = Path.Combine(runtimeRoot, "fifa21-online", "runtime-source", "ultimateteam21"),
        ["ULTIMATETEAM_POSTGRES_ROOT"] = Path.Combine(runtimeRoot, "fifa21-online", "postgres"),
        ["ULTIMATETEAM_REDIRECTOR_PORT"] = "42230",
    };

    private string claimToken = "";

    public async Task StartHostAsync(HostAddressOption address, bool fifa20Hosting, string? advertised = null)
    {
        if (HostState is HostState.Starting or HostState.Stopping) throw new InvalidOperationException("The host is already starting or stopping.");
        if (IsHostRunning) throw new InvalidOperationException("This PC is already hosting FIFA 21. Stop hosting first to change the address.");
        // The standalone admin panel uses the same database: it stops before the host starts (the host serves the panel too).
        if (IsAdminServerRunning) await StopAdminServerAsync();
        if (fifa20Hosting) throw new InvalidOperationException("FIFA 20 Online is hosting on this PC. Both use UDP 17502 for QoS; stop the FIFA 20 host first.");
        if (IsGuestConnected) throw new InvalidOperationException("This PC is connected to another FIFA 21 host as a Guest. Disconnect first.");
        if (!File.Exists(ServerExe)) throw new InvalidOperationException("The FIFA 21 online server is missing from this launcher build. Download the complete launcher again.");
        StopOrphanHost();

        var busy = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().ToList();
        string[] conflicts = TcpServices
            .Where(service => busy.Any(endpoint => endpoint.Port == service.Port &&
                (service.Port == 42230 || endpoint.Address.Equals(IPAddress.Any) || endpoint.Address.ToString() == address.Address)))
            .Select(service => $"{service.Name} TCP {service.Port}").ToArray();
        if (conflicts.Length > 0)
            throw new InvalidOperationException("These ports are already used on this PC: " + string.Join(", ", conflicts) +
                                                ". Stop FIFA 21 Local services (Server page → Stop all) or any other FIFA 21 server, then start hosting again.");

        HostAddress = address.Address;
        SetHost(HostState.Starting, $"Preparing the FIFA 21 host on {address.Address}…", []);
        Log($"FIFA 21 host start requested on {address.Address} (LAN {address.InterfaceName}).");
        Directory.CreateDirectory(HostHome);
        Dictionary<string, string> env = ServerEnvironment();

        if (!File.Exists(Path.Combine(HostHome, "certs", "spring18-cert.pem")))
        {
            (int code, string output) = await RunServerCommandAsync(["generate-certs"], env, TimeSpan.FromSeconds(90));
            Log("Host certificates generated on this PC: " + output.Split('\n').FirstOrDefault()?.Trim());
            if (code != 0) Fail($"Certificate generation failed (exit {code}): {Tail(output, 3)}");
        }
        int databasePort = WriteHostConfig();

        string serverLog = Path.Combine(LogsRoot, "host-server.log"), redirectorLog = Path.Combine(LogsRoot, "host-redirector.log");
        File.WriteAllText(serverLog, $"[{DateTimeOffset.Now:O}] Starting FIFA 21 host on {address.Address} (PostgreSQL 127.0.0.1:{databasePort}){Environment.NewLine}");
        File.WriteAllText(redirectorLog, "");
        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var errors = new List<string>();
        bool relayReady = false;
        hostStopRequested = false;

        redirectorProcess = StartServer(["redirector"], env, redirectorLog, null);
        // A fresh account-claim token per host session: only launchers holding this host's code may name accounts.
        // It reaches the server through its environment only (never a command line or log).
        claimToken = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        var serveEnv = new Dictionary<string, string>(env) { ["ULTIMATETEAM21_ACCOUNT_CLAIM_TOKEN"] = claimToken };
        serverProcess = StartServer(
            ["serve", "--host", address.Address, "--lsx-mode", "off", "--player-identity-mode", "peer-ip",
             "--gameplay-relay", "on", "--gameplay-relay-bind", address.Address, "--gameplay-relay-advertised", advertised ?? address.Address,
             "--gameplay-relay-port-start", RelayPortStart.ToString(), "--gameplay-relay-port-end", relayPortEndForSession.ToString(),
             "--same-pc-guest-address", SamePcServerAddress.ToString(),
             // The admin panel, loopback only and behind the administrator sign-in (AntiRevival.AdminPanel.cs).
             "--panel-api-port", AdminPanelPort.ToString(), "--panel-admins", PanelAdminsPath],
            serveEnv, serverLog, line =>
            {
                if (line.Contains("Ultimate Team (C#) READY", StringComparison.Ordinal)) ready.TrySetResult(true);
                if (line.Contains("GAMEPLAY RELAY READY", StringComparison.Ordinal)) relayReady = true;
                if (line.StartsWith("error:", StringComparison.OrdinalIgnoreCase) || line.Contains("FAILED REQUIRED", StringComparison.Ordinal))
                    lock (errors) errors.Add(line.Trim());
            });
        Process server = serverProcess;
        server.Exited += (_, _) => OnHostExited(server);
        File.WriteAllText(HostPidPath, JsonSerializer.Serialize(new { server = server.Id, redirector = redirectorProcess.Id }));

        Task done = await Task.WhenAny(ready.Task, server.WaitForExitAsync(), Task.Delay(TimeSpan.FromSeconds(180)));
        if (done != ready.Task)
        {
            string reason = server.HasExited
                ? $"The FIFA 21 server exited (code {SafeExit(server)}). " + string.Join(" ", errors.DefaultIfEmpty(Tail(ReadShared(serverLog), 3)))
                : "The FIFA 21 server did not report ready within 180 seconds (first start creates the database; check host-server.log).";
            await StopProcessesAsync(env);
            Fail(reason);
        }
        await Task.Delay(500);
        InstanceRegistry.Current.Claim(InstanceRegistry.Fifa21Host);
        Log($"Host server bound to {address.Address} (LAN/ZeroTier listeners) and {SamePcServerAddress} (same-PC guest, loopback only); redirector on 0.0.0.0:42230.");
        await VerifyHostAsync(relayReady, databasePort);
    }

    /// <summary>
    /// The port of the host's own PostgreSQL cluster when its postmaster is running (postmaster.pid: line 1 the process id,
    /// line 4 the port), otherwise null.
    /// </summary>
    private int? RunningClusterPort()
    {
        try
        {
            // The data folder is versioned (data-18); the running cluster's folder is the one with a postmaster.pid.
            string root = Path.Combine(HostHome, "runtime", "postgres");
            string? pidFile = Directory.Exists(root)
                ? Directory.EnumerateDirectories(root, "data*").Select(folder => Path.Combine(folder, "postmaster.pid")).FirstOrDefault(File.Exists)
                : null;
            if (pidFile is null) return null;
            string[] lines = File.ReadAllLines(pidFile);
            if (lines.Length < 4 || !int.TryParse(lines[0].Trim(), out int pid) || !int.TryParse(lines[3].Trim(), out int port)) return null;
            using Process postmaster = Process.GetProcessById(pid);
            return !postmaster.HasExited && postmaster.ProcessName.Equals("postgres", StringComparison.OrdinalIgnoreCase) ? port : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException) { return null; }
    }

    /// <summary>Host-only config: a private PostgreSQL port so an existing FIFA 21 / Aurora install on 5432 is never touched.</summary>
    private int WriteHostConfig()
    {
        string path = Path.Combine(HostHome, "config", "config.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        JsonObject config = File.Exists(path) && JsonNode.Parse(File.ReadAllText(path)) is JsonObject existing ? existing : new JsonObject();
        config["display_name"] ??= "Anti Revival Host";
        // A configured club name replaces every player's own club name (ServerConfig.ForPlayer keeps a configured name), so
        // each account's club would be "Host FC". Earlier Anti Grind builds wrote exactly these values; only those go.
        if (config["club_name"]?.GetValue<string>() == "Host FC" && config["club_abbr"]?.GetValue<string>() == "HST")
        {
            config.Remove("club_name");
            config.Remove("club_abbr");
        }
        JsonObject database = config["database"] as JsonObject ?? new JsonObject();
        int port = database["managed_port"]?.GetValue<int>() ?? 55432;
        // The host's own cluster may already be running (left by a crash, or started by a tool); the server attaches to it
        // and refuses any other port, so its port is kept rather than treated as taken.
        if (RunningClusterPort() is { } running) port = running;
        else
        {
            var busy = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Select(endpoint => endpoint.Port).ToHashSet();
            while (busy.Contains(port) && port < 55500) port++;
        }
        database["managed_port"] = port;
        config["database"] = database;
        File.WriteAllText(path, config.ToJsonString(JsonOptions));
        return port;
    }

    public async Task VerifyHostAsync(bool? relayReady = null, int? databasePort = null)
    {
        if (!IsHostRunning)
        {
            SetHost(HostState.Stopped, "Not hosting.", []);
            return;
        }
        string a = HostAddress;
        databasePort ??= ReadDatabasePort();
        relayReady ??= ReadShared(Path.Combine(LogsRoot, "host-server.log")).Contains("GAMEPLAY RELAY READY", StringComparison.Ordinal);
        var checks = new List<ServiceCheck>
        {
            await Check("TLS redirector", true, () => NetProbe.RedirectorAsync(a, 42230)),
            await Check("Blaze / Fire2", true, () => NetProbe.BlazePingAsync(a, 44321)),
            await Check("FUT HTTP", true, async () => { var r = await NetProbe.HttpAsync(HttpMethod.Get, $"http://{a}:8090/"); return r.Status == 200 ? $"{a}:8090 HTTP 200" : throw new InvalidDataException($"HTTP {r.Status}"); }),
            await Check("QoS HTTP", true, async () => { var r = await NetProbe.HttpAsync(HttpMethod.Get, $"http://{a}:17502/qos/qos?qtyp=1"); return r.Status == 200 && r.Body.Contains("<qosport>") ? $"{a}:17502 QoS discovery answered" : throw new InvalidDataException($"HTTP {r.Status}"); }),
            await Check("QoS UDP", true, () => NetProbe.QosUdpAsync(a, QosUdpPort)),
            await Check("SSF", true, async () => { var r = await NetProbe.HttpAsync(HttpMethod.Get, $"http://{a}:10853/"); return $"{a}:10853 HTTP {r.Status} (service answers)"; }),
            await Check("EASW", false, async () => { var r = await NetProbe.HttpAsync(HttpMethod.Get, $"http://{a}:42232/"); return $"{a}:42232 HTTP {r.Status} (service answers)"; }),
            await Check("PostgreSQL", true, async () => await NetProbe.IsTcpOpenAsync("127.0.0.1", databasePort.Value) ? $"private club database on 127.0.0.1:{databasePort}" : throw new IOException("not listening")),
            new ServiceCheck("Gameplay relay", false, relayReady.Value,
                relayReady.Value ? $"UDP {RelayPortStart}-{relayPortEndForSession} on {a}; capacity {Fifa21RelayPortPlan.MatchCapacity(RelayPortStart, relayPortEndForSession)} simultaneous match(es), two ports per match"
                                 : "The server did not log GAMEPLAY RELAY READY"),
        };
        foreach (ServiceCheck check in checks) Log($"Host check {(check.Ok ? "OK  " : "FAIL")} {check.Name}: {check.Detail}");
        string failed = string.Join(", ", checks.Where(c => c.Required && !c.Ok).Select(c => c.Name));
        SetHost(failed.Length == 0 ? HostState.Running : HostState.Degraded,
            failed.Length == 0 ? $"Hosting FIFA 21 on {a}. Every required service answered its own protocol check."
                               : $"The server is running, but these required services failed their check: {failed}.", checks);
    }

    public async Task StopHostAsync()
    {
        await SaveClubNowAsync(final: true);
        if (!IsHostRunning && redirectorProcess is not { HasExited: false })
        {
            relayPortEndForSession = RelayPortEnd;
            SetHost(HostState.Stopped, "Not hosting.", []);
            return;
        }
        SetHost(HostState.Stopping, "Stopping the FIFA 21 server, redirector and database…", HostChecks);
        hostStopRequested = true;
        await StopProcessesAsync(ServerEnvironment());
        relayPortEndForSession = RelayPortEnd;
        InstanceRegistry.Current.Release(InstanceRegistry.Fifa21Host);
        SetHost(HostState.Stopped, "Hosting stopped. The server, redirector and its PostgreSQL database are shut down.", []);
        Log("FIFA 21 host stopped by the user.");
    }

    private async Task StopProcessesAsync(Dictionary<string, string> env)
    {
        foreach (Process? process in new[] { serverProcess, redirectorProcess })
        {
            if (process is { HasExited: false })
            {
                try { process.Kill(entireProcessTree: true); await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)); }
                catch (Exception error) when (error is InvalidOperationException or Win32Exception or TimeoutException) { }
            }
        }
        // The managed PostgreSQL cluster runs detached from the server; stop it explicitly.
        (int code, string output) = await RunServerCommandAsync(["postgres", "stop"], env, TimeSpan.FromSeconds(60));
        Log(code == 0 ? "FIFA 21 host database stopped." : $"PostgreSQL stop returned {code}: {Tail(output, 2)}");
        try { File.Delete(HostPidPath); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private void OnHostExited(Process process)
    {
        try { HandleServerExit(process); } catch (Exception error) { Log("Host exit handling failed: " + error.Message); }
    }

    private void HandleServerExit(Process process)
    {
        if (!ReferenceEquals(process, serverProcess) || hostStopRequested || HostState == HostState.Starting) return;
        string reason = $"The FIFA 21 server stopped unexpectedly (exit {SafeExit(process)}). " + Tail(ReadShared(Path.Combine(LogsRoot, "host-server.log")), 3);
        Log(reason);
        SetHost(HostState.Failed, reason, []);
        _ = StopProcessesAsync(ServerEnvironment());
    }

    private void StopOrphanHost()
    {
        try
        {
            if (!File.Exists(HostPidPath)) return;
            JsonObject? pids = JsonNode.Parse(File.ReadAllText(HostPidPath)) as JsonObject;
            foreach (string key in new[] { "server", "redirector" })
            {
                int id = pids?[key]?.GetValue<int>() ?? 0;
                try
                {
                    using Process orphan = Process.GetProcessById(id);
                    if (orphan.ProcessName.Equals("AntiRevival21-UltimateTeam-Server", StringComparison.OrdinalIgnoreCase))
                    {
                        orphan.Kill(true);
                        Log($"Stopped a FIFA 21 {key} left running by a previous launcher session (PID {id}).");
                    }
                }
                catch (ArgumentException) { }
            }
        }
        catch (Exception error) when (error is IOException or JsonException or InvalidOperationException or Win32Exception) { }
        try { File.Delete(HostPidPath); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private int ReadDatabasePort()
    {
        try { return JsonNode.Parse(File.ReadAllText(Path.Combine(HostHome, "config", "config.json")))?["database"]?["managed_port"]?.GetValue<int>() ?? 55432; }
        catch (Exception error) when (error is IOException or JsonException or InvalidOperationException) { return 55432; }
    }

    public Task<(bool Present, string Detail)> GetFirewallStatusAsync(string address) =>
        HostFirewall.GetStatusAsync(FirewallGroup, address, FirewallRules.Length);

    public string DescribeFirewallChange(HostAddressOption address) => HostFirewall.Describe(FirewallGroup, address, FirewallRules);

    public async Task<string> ApplyFirewallAsync(HostAddressOption address)
    {
        int code = await HostFirewall.ApplyAsync(FirewallGroup, "Anti Revival FIFA 21 Host", address, FirewallRules);
        Log(code == 0 ? $"FIFA 21 firewall rules applied for {address.Address} from {address.RemoteSubnet}." : $"FIFA 21 firewall change failed (exit {code}).");
        return code == 0 ? "Firewall rules applied." : code == 1223 ? "Windows administrator approval was declined; nothing changed." : $"Windows did not apply the firewall rules (exit {code}).";
    }

    public async Task<string> RemoveFirewallAsync()
    {
        int code = await HostFirewall.RemoveAsync(FirewallGroup);
        Log(code == 0 ? "FIFA 21 firewall rules removed." : $"FIFA 21 firewall rule removal failed (exit {code}).");
        return code == 0 ? "Anti Grind FIFA 21 firewall rules removed." : code == 1223 ? "Windows administrator approval was declined; nothing changed." : $"Windows did not remove the rules (exit {code}).";
    }

    // ------------------------------------------------------------------ guest

    /// <summary>Direct checks from this PC to the Host's real services (no game, no forwarder).</summary>
    public async Task<IReadOnlyList<ServiceCheck>> CheckHostAsync(string hostText)
    {
        string host = ValidateHostAddress(hostText);
        if (!IsGuestConnected) SetGuest(GuestState.Checking, $"Checking {host}…", []);
        Log($"Guest check of FIFA 21 host {host}.");
        var checks = new List<ServiceCheck>
        {
            await Check("TLS redirector", true, () => NetProbe.RedirectorAsync(host, 42230)),
            await Check("Blaze / Fire2", true, () => NetProbe.BlazePingAsync(host, VpsEdition.Fifa21Port(44321))),
            await Check("FUT HTTP", true, async () => { var r = await NetProbe.HttpAsync(HttpMethod.Get, $"http://{host}:{VpsEdition.Fifa21Port(8090)}/"); return r.Status == 200 ? $"{host}:{VpsEdition.Fifa21Port(8090)} HTTP 200" : throw new InvalidDataException($"HTTP {r.Status}"); }),
            await Check("QoS UDP", true, () => NetProbe.QosUdpAsync(host, QosUdpPort)),
            await Check("SSF / EASW", false, async () => $"{host}:{VpsEdition.Fifa21Port(10853)} HTTP {(await NetProbe.HttpAsync(HttpMethod.Get, $"http://{host}:{VpsEdition.Fifa21Port(10853)}/")).Status}, {host}:{VpsEdition.Fifa21Port(42232)} HTTP {(await NetProbe.HttpAsync(HttpMethod.Get, $"http://{host}:{VpsEdition.Fifa21Port(42232)}/")).Status}"),
            new ServiceCheck("Gameplay relay", false, true, $"UDP {RelayPortStart}-{relayPortEndForSession} is allocated by the host only when a match is made; it cannot be tested before matchmaking"),
        };
        // The server identifies players by peer IPv4 (peer-IP mode) and refuses a second Blaze connection for a player that is
        // already connected ("Refusing second Blaze connection for shared player"): it closes the socket at once, which the
        // ping reports as EndOfStream. From this PC that means this PC's own FIFA 21 already holds that address's player.
        int blaze = checks.FindIndex(c => c.Name == "Blaze / Fire2");
        if (blaze >= 0 && !checks[blaze].Ok && checks[blaze].Detail.Contains("EndOfStream", StringComparison.Ordinal) && IsThisPc(host))
            checks[blaze] = checks[blaze] with
            {
                Detail = $"the host closed the Blaze connection at once: a FIFA 21 on this PC is already signed in from {host}. " +
                         "The FIFA 21 server gives one player per network address, so this address already has its player.",
            };
        foreach (ServiceCheck check in checks) Log($"Guest check {(check.Ok ? "OK  " : "FAIL")} {check.Name}: {check.Detail}");
        if (IsGuestConnected) return checks;
        bool ok = checks.Where(c => c.Required).All(c => c.Ok);
        SetGuest(ok ? GuestState.Reachable : GuestState.Failed,
            ok ? $"The FIFA 21 host at {host} answers on every required service. Connect to open your club session."
               : $"{host} did not pass the host checks. See the failed rows below.", checks);
        return checks;
    }

    /// <summary>The host's same-PC listeners, checked from the same-PC guest's own source address (its game's path).</summary>
    private async Task<IReadOnlyList<ServiceCheck>> CheckSamePcHostAsync()
    {
        string host = SamePcServerAddress.ToString();
        Log($"Same-PC guest check of the host on {host} from {SamePcGuestSource}.");
        var checks = new List<ServiceCheck>
        {
            await Check("TLS redirector", true, () => NetProbe.RedirectorAsync(host, 42230)),
            await Check("Blaze / Fire2", true, () => NetProbe.BlazePingAsync(host, 44321, SamePcGuestSource)),
            await Check("FUT HTTP", true, async () =>
            {
                using var http = SourceBoundHttp(SamePcGuestSource, TimeSpan.FromSeconds(15));
                using var response = await http.GetAsync($"http://{host}:8090/");
                return response.IsSuccessStatusCode ? $"{host}:8090 HTTP 200 (from {SamePcGuestSource})" : throw new InvalidDataException($"HTTP {(int)response.StatusCode}");
            }),
            await Check("QoS UDP", true, () => NetProbe.QosUdpAsync(host, QosUdpPort, SamePcGuestSource)),
        };
        foreach (ServiceCheck check in checks) Log($"Same-PC guest check {(check.Ok ? "OK  " : "FAIL")} {check.Name}: {check.Detail}");
        return checks;
    }

    private static bool IsThisPc(string address) =>
        Fifa20OnlineManager.GetAddressOptions().Concat(Fifa20OnlineManager.GetZeroTierOptions()).Any(option => option.Address == address);

    public async Task ConnectAsync(string hostText)
    {
        if (IsGuestConnected) throw new InvalidOperationException("Already connected. Disconnect first.");
        string host = ValidateHostAddress(hostText);
        IReadOnlyList<ServiceCheck> direct = await CheckHostAsync(host);
        if (direct.Any(c => c.Required && !c.Ok)) throw new InvalidOperationException(GuestStatusDetail);

        SetGuest(GuestState.Connecting, $"Starting the local FIFA 21 endpoints for {host}…", direct);
        bool hostIsThisPc = IsThisPc(host);
        var forward = new PortForwarder(host) { Log = Log, Connected = port => ForwardConnected?.Invoke(port), Route = hostIsThisPc ? RouteSamePcGuest : null, RemotePort = VpsEdition.Fifa21Port };
        forward.Start(TcpServices.Select(s => s.Port), [QosUdpPort], skipIfLocalAlreadyServes: hostIsThisPc);
        forwarder = forward;
        GuestHost = host;
        Log($"Guest forwarder for {host}: {string.Join(", ", forward.Active)}" + (forward.Skipped.Count > 0 ? $"; already served locally: {string.Join(", ", forward.Skipped)}" : ""));
        await VerifyGuestAsync(direct);
        if (GuestState == GuestState.Connected) SaveHost(host);
    }

    /// <summary>A real FUT club session through the local endpoints: /ut/auth, then the club's own data.</summary>
    public async Task VerifyGuestAsync(IReadOnlyList<ServiceCheck>? direct = null)
    {
        if (!IsGuestConnected)
        {
            SetGuest(GuestState.Disconnected, "Not connected.", []);
            return;
        }
        string sid = "";
        var session = new List<ServiceCheck>
        {
            await Check("Redirector via 127.0.0.1", true, () => NetProbe.RedirectorAsync("127.0.0.1", 42230)),
            await Check("Blaze via 127.0.0.1", true, () => NetProbe.BlazePingAsync("127.0.0.1", 44321)),
            await Check("FUT sign-in (/ut/auth)", true, async () =>
            {
                const string body = "{\"isReadOnly\":false,\"sku\":\"FUT21PCC\",\"clientVersion\":1,\"locale\":\"en-US\",\"method\":\"authcode\",\"priorityLevel\":4,\"identification\":{\"authCode\":\"\",\"redirectUrl\":\"nucleus:rest\"},\"gameSku\":\"FFA21PCC\"}";
                var r = await NetProbe.HttpAsync(HttpMethod.Post, "http://127.0.0.1:8090/ut/auth", body);
                sid = r.Response.Headers.TryGetValues("X-UT-SID", out var values) ? values.First() : "";
                return r.Status == 200 && sid.StartsWith("ut.", StringComparison.Ordinal) ? "the host issued a FUT session for this PC" : throw new InvalidDataException($"HTTP {r.Status}: {Short(r.Body)}");
            }),
            await Check("Club on host", true, async () =>
            {
                if (sid.Length == 0) throw new InvalidOperationException("no FUT session");
                var headers = new Dictionary<string, string> { ["X-UT-SID"] = sid };
                var credits = await NetProbe.HttpAsync(HttpMethod.Get, "http://127.0.0.1:8090/ut/game/fifa21/user/credits", null, headers);
                var mass = await NetProbe.HttpAsync(HttpMethod.Get, "http://127.0.0.1:8090/ut/game/fifa21/usermassinfo", null, headers);
                Match coins = Regex.Match(credits.Body, "\"name\":\"coins\",\"funds\":(\\d+)"), players = Regex.Match(mass.Body, "\"pileClubPlayers\":(\\d+)");
                return credits.Status == 200 && mass.Status == 200 && coins.Success
                    ? $"{coins.Groups[1].Value} coins, {(players.Success ? players.Groups[1].Value : "?")} club players (this PC's own club)"
                    : throw new InvalidDataException($"credits HTTP {credits.Status}, usermassinfo HTTP {mass.Status}");
            }),
        };
        var all = (direct ?? GuestChecks.Where(c => !session.Any(s => s.Name == c.Name)).ToList()).Concat(session).ToList();
        foreach (ServiceCheck check in session) Log($"Guest check {(check.Ok ? "OK  " : "FAIL")} {check.Name}: {check.Detail}");
        bool ok = session.All(c => c.Ok);
        SetGuest(ok ? GuestState.Connected : GuestState.Failed,
            ok ? $"Connected to {GuestHost}. Your club session on the host works through this PC's FIFA 21 endpoints (127.0.0.1)."
               : "The local endpoints started, but the session checks through them failed. See the failed rows below.", all);
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, bool> routedGuestGames = new();

    /// <summary>
    /// On the host PC: a connection from a game that a same-PC guest launcher registered goes to the server's same-PC
    /// listener from the guest's own loopback source, so that game plays as the guest's account. Every other connection
    /// (this launcher's own game) takes the usual route.
    /// </summary>
    private (IPAddress Remote, IPAddress? Source)? RouteSamePcGuest(IPEndPoint client, int port, bool udp)
    {
        int pid = udp ? LocalConnections.UdpOwner(client) : LocalConnections.TcpOwner(client, new IPEndPoint(IPAddress.Loopback, port));
        if (pid == 0 || !InstanceRegistry.Current.OthersPids(InstanceRegistry.Fifa21SamePcGamePrefix).Contains(pid)) return null;
        if (routedGuestGames.TryAdd(pid, true))
            Log($"Same-PC guest game PID {pid} reached 127.0.0.1:{port}; its connections go to {SamePcServerAddress} from {SamePcGuestSource} (its own player).");
        return (SamePcServerAddress, SamePcGuestSource);
    }

    public void Disconnect()
    {
        if (clubEndpoint is not null)
            try { Task.Run(() => SaveClubNowAsync(final: true)).Wait(TimeSpan.FromSeconds(30)); } catch (AggregateException) { }
        forwarder?.Dispose();
        forwarder = null;
        samePcHost = null;
        InstanceRegistry.Current.ReleaseWhere(claim => claim.StartsWith(InstanceRegistry.Fifa21SamePcGamePrefix, StringComparison.Ordinal));
        Log($"Guest disconnected from {GuestHost}; local FIFA 21 endpoints closed.");
        GuestHost = "";
        SetGuest(GuestState.Disconnected, "Disconnected. The local FIFA 21 endpoints are closed.", []);
    }

    // ------------------------------------------------------------------ plumbing

    private static async Task<ServiceCheck> Check(string name, bool required, Func<Task<string>> probe)
    {
        try { return new ServiceCheck(name, required, true, await probe()); }
        catch (Exception error) { return new ServiceCheck(name, required, false, $"{error.GetType().Name}: {error.Message}"); }
    }

    private Process StartServer(IEnumerable<string> arguments, Dictionary<string, string> env, string logPath, Action<string>? onLine)
    {
        var start = new ProcessStartInfo(ServerExe)
        {
            WorkingDirectory = Path.GetDirectoryName(ServerExe)!, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        foreach (var pair in env) start.Environment[pair.Key] = pair.Value;
        start.Environment.Remove("ULTIMATETEAM_POSTGRES_CONNECTION");     // never a foreign database
        var process = new Process { StartInfo = start, EnableRaisingEvents = true };
        void Write(string? line)
        {
            if (line is null) return;
            lock (logLock) { try { File.AppendAllText(logPath, line + Environment.NewLine); } catch (IOException) { } }
            onLine?.Invoke(line);
        }
        process.OutputDataReceived += (_, a) => Write(a.Data);
        process.ErrorDataReceived += (_, a) => Write(a.Data);
        process.Start();
        job.Add(process);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;
    }

    private async Task<(int Code, string Output)> RunServerCommandAsync(IEnumerable<string> arguments, Dictionary<string, string> env, TimeSpan timeout)
    {
        var output = new StringBuilder();
        Process process = StartServer(arguments, env, Path.Combine(LogsRoot, "host-commands.log"), line => { lock (output) output.AppendLine(line); });
        using var limit = new CancellationTokenSource(timeout);
        try { await process.WaitForExitAsync(limit.Token); }
        catch (OperationCanceledException) { try { process.Kill(true); } catch (InvalidOperationException) { } return (-1, "timed out"); }
        process.WaitForExit();
        lock (output) return (process.ExitCode, output.ToString());
    }

    private void Fail(string reason)
    {
        SetHost(HostState.Failed, reason, []);
        Log("FIFA 21 host start failed: " + reason);
        throw new InvalidOperationException(reason);
    }

    private static int SafeExit(Process process) { try { return process.ExitCode; } catch (InvalidOperationException) { return -1; } }

    private static string ReadShared(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        catch (IOException) { return ""; }
    }

    private static string Tail(string text, int lines) =>
        string.Join(" ", text.Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0).TakeLast(lines));

    private static string Short(string text) => text.Length > 160 ? text[..160] + "…" : text;

    public string ReadLogTail(int lines = 120) => string.Join(Environment.NewLine,
        ReadShared(ActivityLogPath).Split('\n').Select(line => line.TrimEnd('\r')).Where(line => line.Length > 0).TakeLast(lines));

    public void Log(string message)
    {
        lock (logLock)
        {
            try { Directory.CreateDirectory(LogsRoot); File.AppendAllText(ActivityLogPath, $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}] [{InstanceRegistry.Current.Label}] {message}{Environment.NewLine}"); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private void SetHost(HostState state, string detail, IReadOnlyList<ServiceCheck> checks)
    {
        HostState = state; HostStatusDetail = detail; HostChecks = checks;
        StateChanged?.Invoke();
    }

    private void SetGuest(GuestState state, string detail, IReadOnlyList<ServiceCheck> checks)
    {
        GuestState = state; GuestStatusDetail = detail; GuestChecks = checks;
        StateChanged?.Invoke();
    }

    // ------------------------------------------------------------------ automatic Host / Guest play (FIFA 21)

    /// <summary>FIFA 21 join code: AR21:&lt;ip&gt;[,&lt;ip&gt;…]:&lt;trust anchor&gt;. The FIFA 21 server identifies players by the
    /// address they connect from (peer-IP mode). The trust anchor is the host's public GOS 2015 CA modulus (base64url,
    /// 256 bytes) that the original trust patch installs in the guest's game; the host's redirector does not send its CA,
    /// and there is no server to download it from, so the code carries it. The guest checks it against the redirector's
    /// certificate signature before using it. It is public data, never a key.</summary>
    public static IReadOnlyList<string> ParseCode(string text) => ParseInvite(text).Hosts;

    /// <summary>AR21:&lt;ips&gt;:&lt;trust anchor&gt;:&lt;account-claim token&gt; (older codes lack the last parts).</summary>
    public static (IReadOnlyList<string> Hosts, byte[]? Anchor, string? Token) ParseInvite(string text)
    {
        text = (text ?? "").Trim();
        if (IPAddress.TryParse(text, out _)) return ([ValidateHostAddress(text)], null, null);
        string[] parts = text.Split(':');
        string? token = null;
        if (parts.Length == 4)
        {
            token = parts[3];
            if (!System.Text.RegularExpressions.Regex.IsMatch(token, "^[0-9a-f]{48}$"))
                throw new FormatException("The FIFA 21 code is damaged (its account part is not valid). Copy the whole code again.");
            parts = parts[..3];
        }
        if (parts.Length is < 2 or > 3 || parts[0] != "AR21")
            throw new FormatException("Paste the FIFA 21 code from the host (it starts with AR21:).");
        var hosts = parts[1].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(ValidateHostAddress).Distinct().ToList();
        if (hosts.Count is 0 or > 8) throw new FormatException("The FIFA 21 code must contain 1 to 8 host addresses.");
        byte[]? anchor = null;
        if (parts.Length == 3)
        {
            try { anchor = Convert.FromBase64String(parts[2].Replace('-', '+').Replace('_', '/') + new string('=', (4 - parts[2].Length % 4) % 4)); }
            catch (FormatException) { throw new FormatException("The FIFA 21 code is damaged (its trust part is not valid). Copy the whole code again."); }
            if (anchor.Length != 256) throw new FormatException("The FIFA 21 code is damaged (its trust part has the wrong length). Copy the whole code again.");
        }
        return (hosts, anchor, token);
    }

    // ---- account profiles: the account an address plays as on the host (server: Access/PeerAccounts, POST /antirevival/v1/account)

    /// <summary>Start FIFA 21 through Steam (Steam's FIFA 21 or a Non-Steam Game shortcut) instead of directly; FIFA 21's own setting.</summary>
    public bool LaunchViaSteam
    {
        get => LoadSettings()["launchViaSteam"]?.GetValue<bool>() == true;
        set => SaveSettings(settings => settings["launchViaSteam"] = value);
    }

    /// <summary>FIFA 21 account names for Host &amp; Play and Join &amp; Play (saved in FIFA 21's settings).</summary>
    public AccountProfiles Accounts => accounts ??= new AccountProfiles(LoadSettings, SaveSettings);
    private AccountProfiles? accounts;

    /// <summary>Null when valid, otherwise why (the same rule the server applies).</summary>
    public static string? AccountProblem(string account) => AccountProfiles.Problem(account);

    /// <summary>The VPS launcher's "server unreachable" text: no host to check, so name what usually blocks it.</summary>
    internal static string VpsUnreachable(IEnumerable<string> tried) =>
        "The Anti Grind server did not answer (" + string.Join(" | ", tried) + "). The server may be down, or a VPN or firewall " +
        "on this PC is in the way: turn the VPN off (or let the server address bypass it), then press Play again. Diagnostics shows what is blocked.";

    /// <summary>
    /// Claims <paramref name="account"/> on the host at <paramref name="address"/> for the address this PC dials it from, which is
    /// the address its game's connections arrive from. The server derives the account's identity from its name (lower case),
    /// so a name is one account. Returns the server's view of the account.
    /// </summary>
    /// <summary>An HTTP client whose connections leave from <paramref name="source"/> (a same-PC guest's own loopback address).</summary>
    private static HttpClient SourceBoundHttp(IPAddress? source, TimeSpan timeout)
    {
        var handler = new SocketsHttpHandler { UseProxy = false };
        if (source is not null)
            handler.ConnectCallback = async (context, cancel) =>
            {
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    socket.Bind(new IPEndPoint(source, 0));
                    await socket.ConnectAsync(context.DnsEndPoint.Host, context.DnsEndPoint.Port, cancel);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch { socket.Dispose(); throw; }
            };
        return new HttpClient(handler, disposeHandler: true) { Timeout = timeout };
    }

    /// <summary>
    /// Anti Grind hub (2026-11-06): the account's friends (account names) and the opponent of a tournament match due now, sent
    /// with every claim; the server pairs online Friendlies with friends first and, while <see cref="ClaimPlayWith"/> stands,
    /// only with that player.
    /// </summary>
    public IReadOnlyList<string> ClaimFriends { get; set; } = [];
    public string? ClaimPlayWith { get; set; }
    private (string Address, string Token, string Account, IPAddress? Source)? lastClaim;

    /// <summary>Claims again with the current friends and play-with choice (Play with a friend while FIFA 21 runs).</summary>
    public async Task RefreshClaimAsync()
    {
        if (lastClaim is not { } claim || !IsGuestConnected) throw new InvalidOperationException("Start FIFA 21 with Play first.");
        await ClaimAccountAsync(claim.Address, claim.Token, claim.Account, claim.Source);
        Log(ClaimPlayWith is { Length: > 0 } with ? $"Online Friendlies now pair you only with {with}." : "Online Friendlies pair anyone (friends first).");
    }

    private async Task<(long PersonaId, string DisplayName, string ClubName, string ClubAbbr)> ClaimAccountAsync(string address, string token, string account, IPAddress? source = null)
    {
        using var http = SourceBoundHttp(source, TimeSpan.FromSeconds(30));
        var body = new JsonObject
        {
            ["token"] = token, ["account"] = account, ["playWith"] = ClaimPlayWith,
            ["friends"] = new JsonArray(ClaimFriends.Select(name => (JsonNode?)JsonValue.Create(name)).ToArray()),
        };
        using var content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await http.PostAsync($"http://{address}:{VpsEdition.Fifa21Port(8090)}/antirevival/v1/account", content);
        string text = await response.Content.ReadAsStringAsync();
        JsonObject? reply = null;
        try { reply = JsonNode.Parse(text) as JsonObject; } catch (JsonException) { }
        if (response.IsSuccessStatusCode && reply?["ok"]?.GetValue<bool>() == true)
        {
            lastClaim = (address, token, account, source);
            return (reply["personaId"]!.GetValue<long>(), reply["displayName"]!.GetValue<string>(), reply["clubName"]!.GetValue<string>(), reply["clubAbbr"]!.GetValue<string>());
        }
        string error = reply?["error"]?.GetValue<string>() ?? $"HTTP {(int)response.StatusCode}";
        throw new InvalidOperationException(error switch
        {
            "account_in_use_elsewhere" => $"The account '{account}' is already playing on this host from another PC. Choose another account.",
            "account_in_use" => $"'{account}' is in a FIFA 21 session on this host right now. Close that game first.",
            "address_playing_another_account" => "This PC's FIFA 21 is still signed in to the host with another account. Close FIFA 21 first, then switch accounts.",
            "address_playing_without_account" => "This PC's FIFA 21 is still signed in to the host without an account. Close FIFA 21 first, then press the button again.",
            "account_name_invalid" => "The host refused the account name (3-16 letters, digits, '_', '.' or '-').",
            "bad_claim_token" => "The host did not accept this code's account token: it is from an earlier host session. Ask the host for the current code.",
            "account_claims_disabled" or "HTTP 404" => "This host's FIFA 21 server does not support account selection. The host needs the current Anti Grind launcher.",
            _ => "The host refused the account: " + error,
        });
    }

    /// <summary>The "Account" step: claims the account on the host and reports what the server will serve the game.</summary>
    private async Task ClaimStepAsync(string address, string? token, string account, bool host, IPAddress? source = null)
    {
        if (string.IsNullOrEmpty(token))
            StepFail("Account", host ? "This host session has no account token; stop hosting and press Host & Play again."
                                     : "This code has no account part (it is from an older Anti Grind host). Ask the host for the current FIFA 21 code.");
        Step("Account", null, $"signing this PC in to the host as '{account}'");
        try
        {
            var served = await ClaimAccountAsync(address, token!, account, source);
            if (!string.Equals(served.DisplayName, account, StringComparison.OrdinalIgnoreCase))
                StepFail("Account", $"The host serves the persona '{served.DisplayName}' instead of '{account}'.");
            Accounts.Remember(host, account);
            Step("Account", true, $"'{account}' (persona {served.DisplayName}, id {served.PersonaId}), club {served.ClubName} ({served.ClubAbbr}), confirmed by the host");
        }
        catch (Exception error) when (error is InvalidOperationException or HttpRequestException or TaskCanceledException)
        {
            StepFail("Account", error.Message);
        }
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public IReadOnlyList<ServiceCheck> PlaySteps { get; private set; } = [];
    public string PlayRole { get; private set; } = "";
    public string SessionCode { get; private set; } = "";

    // ------------------------------------------------------------------ Overview (match history and statistics)

    /// <summary>The host server this session plays on and its account-claim token: where the Overview is read from.</summary>
    private (string Address, string Token, IPAddress? Source)? overviewEndpoint;

    /// <summary>The last Overview read from a host, kept so it can be shown after a restart (labelled with its time).</summary>
    public string OverviewCachePath => Path.Combine(DataRoot, "overview-cache.json");

    /// <summary>True while this launcher hosts or is joined to a FIFA 21 host it can read the Overview from.</summary>
    public bool CanFetchOverview => overviewEndpoint is not null && (IsHostRunning || IsGuestConnected || VpsEdition.Enabled);

    /// <summary>
    /// Reads the Overview from the host server (<c>GET /antirevival/v1/overview</c> with the claim token) and saves it as
    /// the local copy: <c>{fetchedAt, source, data}</c>.
    /// </summary>
    public async Task<JsonObject> FetchOverviewAsync()
    {
        if (overviewEndpoint is not { } endpoint || !CanFetchOverview)
            throw new InvalidOperationException("Host or join a FIFA 21 session to read the latest match history from the host.");
        using HttpClient http = SourceBoundHttp(endpoint.Source, TimeSpan.FromSeconds(12));
        using var request = new HttpRequestMessage(HttpMethod.Get, $"http://{endpoint.Address}:{VpsEdition.Fifa21Port(8090)}/antirevival/v1/overview");
        request.Headers.Add("X-AntiRevival-Token", endpoint.Token);
        using HttpResponseMessage response = await http.SendAsync(request);
        string body = await response.Content.ReadAsStringAsync();
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            throw new InvalidOperationException("The host's FIFA 21 server has no match history yet: the host needs Anti Grind Launcher 3.0.0 or newer.");
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"The host refused the Overview request (HTTP {(int)response.StatusCode}). Join again with the host's current code.");
        JsonObject data = JsonNode.Parse(body) as JsonObject ?? throw new InvalidDataException("The host sent an empty Overview.");
        var saved = new JsonObject
        {
            ["fetchedAt"] = DateTimeOffset.Now.ToString("O"),
            ["source"] = IsHostRunning ? "this PC (you are hosting)" : VpsEdition.Enabled ? "the Anti Grind server" : $"host {endpoint.Address}",
            ["data"] = data,
        };
        Directory.CreateDirectory(DataRoot);
        string temporary = OverviewCachePath + ".tmp";
        File.WriteAllText(temporary, saved.ToJsonString());
        File.Move(temporary, OverviewCachePath, overwrite: true);
        return saved;
    }

    /// <summary>The Overview saved by the last successful read, or null.</summary>
    public JsonObject? LoadOverviewCache()
    {
        try { return File.Exists(OverviewCachePath) ? JsonNode.Parse(File.ReadAllText(OverviewCachePath)) as JsonObject : null; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }
    public bool SessionInternet { get; private set; }
    public bool HostsRoutingActive => HostsRouting.Fifa21.HasOurLines();
    private readonly List<ServiceCheck> steps = [];
    private int playInProgress;
    private bool gameLaunched;
    private UpnpGateway? gateway;
    private readonly List<UpnpGateway.Mapping> createdMappings = [];
    private int relayPortEndForSession = RelayPortEnd;
    private readonly System.Collections.Concurrent.ConcurrentQueue<(DateTime At, int Port)> localConnections = new();

    private void Step(string name, bool? ok, string detail)
    {
        int index = steps.FindIndex(s => s.Name == name);
        var row = new ServiceCheck(name, ok is not null, ok == true, ok is null ? "… " + detail : detail);
        if (index >= 0) steps[index] = row; else steps.Add(row);
        PlaySteps = steps.ToList();
        Log($"[{PlayRole}] {name}: {(ok is null ? "working" : ok.Value ? "OK" : "FAILED")} — {detail}");
        StateChanged?.Invoke();
    }

    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    private void StepFail(string stage, string reason)
    {
        Step(stage, false, reason);
        throw new InvalidOperationException($"{stage}: {reason}");
    }

    public string GamePath
    {
        get
        {
            string saved = LoadSettings()["fifa21GamePath"]?.GetValue<string>() ?? "";
            if (File.Exists(saved)) return saved;
            var roots = new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) }
                .Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase);
            string[] relative = [@"EA Games\FIFA 21\FIFA21.exe", @"Origin Games\FIFA 21\FIFA21.exe", @"Steam\steamapps\common\FIFA 21\FIFA21.exe"];
            return roots.SelectMany(root => relative.Select(item => Path.Combine(root, item))).FirstOrDefault(File.Exists) ?? saved;
        }
    }

    public void SaveGamePath(string path)
    {
        path = Path.GetFullPath(path.Trim().Trim('"'));
        if (!File.Exists(path) || !string.Equals(Path.GetFileName(path), "FIFA21.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Select the main FIFA21.exe file.");
        SaveSettings(settings => settings["fifa21GamePath"] = path);
    }

    private static IEnumerable<UpnpGateway.Mapping> RequiredBaseMappings() =>
        TcpServices.Select(s => new UpnpGateway.Mapping("TCP", s.Port))
            .Append(new UpnpGateway.Mapping("UDP", QosUdpPort));

    /// <summary>Host: router (UPnP) + FIFA 21 server/redirector/database + firewall + this PC's own game endpoints + routing + FIFA21.exe.</summary>
    public async Task HostAndPlayAsync(HostAddressOption lan, bool otherGameActive, Func<string, bool> confirmFirewall, string account)
    {
        if (otherGameActive) throw new InvalidOperationException("A FIFA 20 session is running. Stop it before starting FIFA 21.");
        if (AccountProblem(account) is { } accountProblem) throw new InvalidOperationException(accountProblem);
        if (IsGuestConnected && PlayRole != "Host") throw new InvalidOperationException("A FIFA 21 Guest session is running. Stop it before hosting.");
        if (Interlocked.Exchange(ref playInProgress, 1) == 1) throw new InvalidOperationException("A Play action is already running.");
        PlayRole = "Host";
        steps.Clear();
        gameLaunched = false;
        bool startedHere = false;
        try
        {
            if (!File.Exists(GamePath)) StepFail("FIFA 21", "FIFA21.exe was not found. Choose it under Advanced → Game files.");
            string primary = lan.Address;
            var addresses = new List<string> { lan.Address };
            if (!IsHostRunning)
            {
                startedHere = true;
                relayPortEndForSession = RelayPortEnd;
                if (lan.Mode == NetworkMode.ZeroTier)
                {
                    // ZeroTier mode: guests dial the host's ZeroTier address only. No router mappings are created.
                    Step("Network", true, $"ZeroTier address {lan.Address} ({lan.InterfaceName}); guests must be on the same ZeroTier network. Router mappings are not used.");
                    // Not fatal (this PC can still play on its own host), but guests will not get through until it is fixed.
                    if (await NetworkPath.KeepZeroTierOutsideTunnelAsync() is { } path) Step("ZeroTier path", path.Ok, path.Detail);
                    SessionInternet = false;
                }
                else
                {
                    Step("Network", true, $"LAN address {lan.Address} ({lan.InterfaceName})");
                    (bool mapped, IPAddress? publicIp, _) = await MapRouterAsync(lan);
                    if (mapped && publicIp is not null) { addresses.Add(publicIp.ToString()); primary = publicIp.ToString(); }
                    SessionInternet = mapped;
                    if (mapped)
                        Step("Internet guests", true, $"guests on other networks join through {publicIp}; guests on your network use {lan.Address}. The gameplay relay supports {Fifa21RelayPortPlan.MatchCapacity(RelayPortStart, relayPortEndForSession)} simultaneous match(es). Both addresses are in the code.");
                    else
                        Warn("Internet guests", $"Only guests on your own network ({lan.RemoteSubnet}) can join this session; hosting itself is fine. " +
                                                $"Internet guests cannot, because the Router step could not forward the required ports. {RouterFallbackReason}");
                }
                Step("Host services", null, $"starting the FIFA 21 server, redirector and database on {lan.Address} (the first start creates the database)");
                try { await StartHostAsync(lan, otherGameActive, primary); }
                catch (Exception error) { StepFail("Host services", error.Message); }
            }
            if (HostState != HostState.Running) StepFail("Host services", HostStatusDetail);
            Step("Host services", true, "server, redirector and database answered their protocol checks");

            (bool ready, string detail) = await HostFirewall.GetScopedStatusAsync(FirewallGroup, SessionInternet);
            if (!ready)
            {
                if (confirmFirewall(HostFirewall.DescribeScoped(FirewallGroup, FirewallRules, SessionInternet)))
                {
                    int code = await HostFirewall.ApplyScopedAsync(FirewallGroup, "Anti Revival FIFA 21 Host", FirewallRules, SessionInternet);
                    (ready, detail) = await HostFirewall.GetScopedStatusAsync(FirewallGroup, SessionInternet);
                    Step("Firewall", ready, ready ? detail : code == 1223 ? "Windows approval was declined; guests on other PCs will be blocked." : $"Windows did not apply the rules (exit {code}).");
                }
                else Step("Firewall", false, "Not changed (declined). This PC can play on its own host, but guests on other PCs will be blocked.");
            }
            else Step("Firewall", true, detail);

            await ClaimStepAsync(lan.Address, claimToken, account, host: true);
            overviewEndpoint = (lan.Address, claimToken, null);
            // Portable clubs: the host plays this player's main club, the same one they play when joining others.
            await SyncClubStepAsync(lan.Address, claimToken, account, null, host: true);

            string hostAnchor = Path.Combine(HostHome, AnchorFile);
            if (!File.Exists(hostAnchor) || new FileInfo(hostAnchor).Length != 256)
                StepFail("Invite", "The host's trust anchor (local-gos2015-modulus.bin) is missing; stop and start hosting again so the server recreates it.");
            SessionCode = "AR21:" + string.Join(",", addresses) + ":" + Base64Url(File.ReadAllBytes(hostAnchor)) + ":" + claimToken;
            Step("Invite", true, $"Give your friends the code shown below (it lists {string.Join(", ", addresses)} and this host's public trust anchor).");
            await PlayOnHostAsync(lan.Address, isHost: true, HostHome);
        }
        catch when (startedHere && !gameLaunched)
        {
            Log("FIFA 21 Host & Play failed before the game started; rolling back this attempt.");
            await StopPlayCoreAsync(removeRouting: false);
            throw;
        }
        finally { Interlocked.Exchange(ref playInProgress, 0); }
    }

    /// <summary>Guest: pick a reachable host address, open this PC's FIFA 21 endpoints to it, verify the club session, route, start FIFA21.exe.</summary>
    public async Task GuestAndPlayAsync(string codeText, bool otherGameActive, NetworkMode mode, string account, string? hostAddressOverride = null)
    {
        if (AccountProblem(account) is { } accountProblem) throw new InvalidOperationException(accountProblem);
        if (otherGameActive) throw new InvalidOperationException("A FIFA 20 session is running. Stop it before starting FIFA 21.");
        if (IsHostRunning) throw new InvalidOperationException("This PC is hosting FIFA 21. Stop it before joining another host.");
        if (Interlocked.Exchange(ref playInProgress, 1) == 1) throw new InvalidOperationException("A Play action is already running.");
        PlayRole = "Guest";
        steps.Clear();
        gameLaunched = false;
        try
        {
            if (!File.Exists(GamePath)) StepFail("FIFA 21", "FIFA21.exe was not found. Choose it under Advanced → Game files.");
            IReadOnlyList<string> hosts;
            byte[]? anchor;
            string? token;
            try { (hosts, anchor, token) = ParseInvite(codeText); }
            catch (FormatException error) { StepFail("Join code", error.Message); throw; }
            if (anchor is null)
                StepFail("Join code", "This code has no trust part (it is from an older Anti Grind or is just an address). Ask the host to copy the current FIFA 21 code.");
            string? preferredHost;
            try { preferredHost = HostAddressOverride.Normalize(hostAddressOverride); }
            catch (FormatException error) { StepFail("Host address", error.Message); throw; }
            if (preferredHost is not null)
            {
                hosts = HostAddressOverride.Prioritize(hosts, preferredHost);
                Step("Host address", true, $"trying {preferredHost} before the other addresses in the invite");
            }
            if (!VpsEdition.Enabled)
            {
                List<HostAddressOption> local = Fifa20OnlineManager.GetAddressOptions(mode);
                if (local.Count == 0) StepFail("Network", Fifa20OnlineManager.NoAddressMessage(mode));
                Step("Network", true, $"{(mode == NetworkMode.ZeroTier ? "ZeroTier" : "LAN")} mode, this PC {local[0].Address} ({local[0].InterfaceName})");
            }
            string? zeroTierBlocker = null;
            if (mode == NetworkMode.ZeroTier && await NetworkPath.KeepZeroTierOutsideTunnelAsync() is { } path)
            {
                Step("ZeroTier path", path.Ok, path.Detail);
                if (!path.Ok) zeroTierBlocker = path.Detail;
            }
            List<string> candidates = Fifa20OnlineManager.AddressesForMode(hosts, mode, preferredHost);
            if (candidates.Count == 0) StepFail(Fifa20OnlineManager.PathStep, Fifa20OnlineManager.NoHostAddressMessage(mode, hosts));
            bool samePc = false;
            if (candidates.FirstOrDefault(IsThisPc) is { } own)
            {
                // The host is this PC: its own address is the path (a router rarely loops the public address back).
                candidates = [own];
                if (InstanceRegistry.Current.OtherHolder(InstanceRegistry.Fifa21Host) is { } hostLauncher)
                {
                    // Another launcher on this PC hosts: join it as a separate player through the same-PC loopback listeners.
                    samePc = true;
                    Step("Same PC", true, $"the host is launcher {hostLauncher.Split('-')[0]} on this PC; this launcher joins as its own player " +
                                          $"({SamePcGuestSource} to {SamePcServerAddress}, loopback only)");
                }
                else if (NewestGame() is { } running)
                    StepFail(Fifa20OnlineManager.PathStep,
                        $"The host in this code is this PC ({own}) and FIFA 21 is already running here (PID {running.Id}), but no other " +
                        "Anti Grind launcher on this PC is hosting it. Close that FIFA 21, or host from one launcher and join from a second one.");
            }
            string chosen = "";
            var tried = new List<string>();
            string? silentZeroTierHost = null;
            foreach (string address in candidates)
            {
                Step(Fifa20OnlineManager.PathStep, null, samePc ? $"checking the host's same-PC listeners ({SamePcServerAddress} from {SamePcGuestSource}: TLS redirector, Blaze, FUT, QoS)"
                                                  : $"checking {address} (TLS redirector, Blaze, FUT, QoS)");
                // A same-PC guest checks the path its own game will use: the host's game already plays from this PC's LAN
                // address, so a check from there would be (correctly) refused as a second connection of that player.
                IReadOnlyList<ServiceCheck> checks = samePc ? await CheckSamePcHostAsync() : await CheckHostAsync(address);
                if (checks.Where(c => c.Required).All(c => c.Ok)) { chosen = address; break; }
                tried.Add($"{address}: {checks.First(c => c.Required && !c.Ok).Name} — {checks.First(c => c.Required && !c.Ok).Detail}");
                if (mode == NetworkMode.ZeroTier && NetworkPath.NothingAnswered(checks.Where(c => c.Required).Select(c => c.Detail))) silentZeroTierHost ??= address;
            }
            if (chosen.Length == 0 && silentZeroTierHost is not null)
                StepFail(Fifa20OnlineManager.PathStep, NetworkPath.ZeroTierUnreachable(silentZeroTierHost, zeroTierBlocker));
            if (chosen.Length == 0)
                StepFail(Fifa20OnlineManager.PathStep, VpsEdition.Enabled ? VpsUnreachable(tried) : "The host could not be reached on any of its addresses. " + string.Join(" | ", tried) +
                                         (mode == NetworkMode.ZeroTier
                                             ? " Check that the host is still hosting and that its Firewall step passed."
                                             : " Check that the host is still hosting and that its firewall and router steps passed."));
            Step(Fifa20OnlineManager.PathStep, true, $"{chosen} answers on every required FIFA 21 service");

            Step("Host trust anchor", null, $"checking the code's trust anchor against {chosen}'s redirector certificate");
            string? mismatch = await VerifyAnchorAsync(chosen, anchor);
            if (mismatch is not null) StepFail("Host trust anchor", mismatch);
            string anchors = Path.Combine(DataRoot, "guest-trust-anchors");
            Directory.CreateDirectory(anchors);
            File.WriteAllBytes(Path.Combine(anchors, AnchorFile), anchor);
            Step("Host trust anchor", true, "the code's trust anchor signed this host's redirector certificate");
            if (samePc)
            {
                // The claim names the account for the same-PC guest's own source address, the address its game will use.
                await SamePcReachableStepAsync();
                await ClaimStepAsync(SamePcServerAddress.ToString(), token, account, host: false, source: SamePcGuestSource);
                if (token is not null) overviewEndpoint = (SamePcServerAddress.ToString(), token, SamePcGuestSource);
                await SyncClubStepAsync(SamePcServerAddress.ToString(), token!, account, SamePcGuestSource, host: false);
                await PlaySamePcGuestAsync(chosen, anchors);
                return;
            }
            // The claim goes to the host directly from this PC, the same source address the game's forwarded connections use.
            await ClaimStepAsync(chosen, token, account, host: false);
            if (token is not null) overviewEndpoint = (chosen, token, null);
            await SyncClubStepAsync(chosen, token!, account, null, host: false);
            await PlayOnHostAsync(chosen, isHost: false, anchors);
        }
        catch when (!gameLaunched)
        {
            if (IsGuestConnected) Disconnect();
            throw;
        }
        finally { Interlocked.Exchange(ref playInProgress, 0); }
    }

    /// <summary>The host's server answers on the same-PC listener from the guest's own source (Blaze TCP).</summary>
    private async Task SamePcReachableStepAsync()
    {
        Step("Same PC", null, $"checking the host's same-PC listeners on {SamePcServerAddress}");
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            socket.Bind(new IPEndPoint(SamePcGuestSource, 0));
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            await socket.ConnectAsync(new IPEndPoint(SamePcServerAddress, 44321), limit.Token);
        }
        catch (Exception error) when (error is SocketException or OperationCanceledException)
        {
            StepFail("Same PC", $"The host's server does not answer on {SamePcServerAddress}:44321 ({error.Message}). The host launcher must be this " +
                                "version or newer: stop hosting there and press Host & Play again.");
        }
        Step("Same PC", true, $"the host's server answers on {SamePcServerAddress} from {SamePcGuestSource}; this launcher joins as its own player");
    }

    private const string FutAuthBody = "{\"isReadOnly\":false,\"sku\":\"FUT21PCC\",\"clientVersion\":1,\"locale\":\"en-US\",\"method\":\"authcode\",\"priorityLevel\":4,\"identification\":{\"authCode\":\"\",\"redirectUrl\":\"nucleus:rest\"},\"gameSku\":\"FFA21PCC\"}";

    /// <summary>
    /// Same-PC guest: the host launcher's local endpoints (127.0.0.1) already serve this PC's games and route this
    /// launcher's game to the same-PC listener. Verifies this account's club session from the guest's own source, then
    /// starts and observes this launcher's own FIFA 21.
    /// </summary>
    private async Task PlaySamePcGuestAsync(string address, string trustAnchors)
    {
        Step("Game endpoints", null, "checking this PC's FIFA 21 endpoints (127.0.0.1, served by the host launcher) and this account's club session");
        if (!await NetProbe.IsTcpOpenAsync("127.0.0.1", 42230) || !await NetProbe.IsTcpOpenAsync("127.0.0.1", 44321))
            StepFail("Game endpoints", "The host launcher's local FIFA 21 endpoints (127.0.0.1:42230 and :44321) are not open. The host must finish Host & Play first.");
        try
        {
            using var http = SourceBoundHttp(SamePcGuestSource, TimeSpan.FromSeconds(20));
            using var auth = await http.PostAsync($"http://{SamePcServerAddress}:8090/ut/auth", new StringContent(FutAuthBody, Encoding.UTF8, "application/json"));
            string sid = auth.Headers.TryGetValues("X-UT-SID", out var values) ? values.First() : "";
            if (!auth.IsSuccessStatusCode || !sid.StartsWith("ut.", StringComparison.Ordinal)) throw new InvalidDataException($"/ut/auth HTTP {(int)auth.StatusCode}");
            using var request = new HttpRequestMessage(HttpMethod.Get, $"http://{SamePcServerAddress}:8090/ut/game/fifa21/user/credits");
            request.Headers.Add("X-UT-SID", sid);
            using var credits = await http.SendAsync(request);
            string text = await credits.Content.ReadAsStringAsync();
            Match coins = Regex.Match(text, "\"name\":\"coins\",\"funds\":(\\d+)");
            if (!credits.IsSuccessStatusCode || !coins.Success) throw new InvalidDataException($"credits HTTP {(int)credits.StatusCode}");
            Log($"Same-PC guest club session verified from {SamePcGuestSource}: {coins.Groups[1].Value} coins.");
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or InvalidDataException or SocketException)
        {
            StepFail("Game endpoints", $"This account's club session on the host could not be opened from {SamePcGuestSource}: {error.Message}");
        }
        samePcHost = address;
        GuestHost = address;
        SetGuest(GuestState.Connected, $"Joined the host on this PC ({address}) as a separate player through {SamePcServerAddress}.", []);
        Step("Game endpoints", true, $"this account's own club session on the host was verified from {SamePcGuestSource}; the host launcher's 127.0.0.1 endpoints route this launcher's game to it");
        await LaunchAndObserveAsync(isHost: false, trustAnchors);
    }

    private async Task PlayOnHostAsync(string address, bool isHost, string trustAnchors)
    {
        if (!IsGuestConnected)
        {
            Step("Game endpoints", null, $"opening FIFA 21's local endpoints (127.0.0.1) to {address}");
            try { await ConnectAsync(address); }
            catch (Exception error) { StepFail("Game endpoints", error.Message); }
        }
        if (GuestState != GuestState.Connected) StepFail("Game endpoints", GuestStatusDetail);
        Step("Game endpoints", true, isHost ? "your game reaches this host's services through 127.0.0.1; your club session was verified"
                                            : $"your club session on {address} was verified through 127.0.0.1");
        await LaunchAndObserveAsync(isHost, trustAnchors);
    }

    // ---- the original v6 launch sequence (Launch-UltimateTeam.ps1 local mode / client-pack Start-Aurora21.ps1), EA App path:
    //      start FIFA 21 -> trust-patch --skip-origin --trust-anchors (Aurora21 server, memory only) -> AntiRevival21-LocalAuthBridge
    //      (one-time local code on stdin) -> hosts routing -> follow a start-up hand-over to a new FIFA21.exe.
    //      The Origin client bootstrap bypass (v6 "direct"/replacement mode for emulated copies) is never applied.

    private const string AnchorFile = "local-gos2015-modulus.bin";
    private string TrustRoot => Path.Combine(runtimeRoot, "fifa21-online", "trust");
    private string AuthBridgeExe => Path.Combine(runtimeRoot, "fifa21-online", "AntiRevival21-LocalAuthBridge.exe");

    /// <summary>Null when the 256-byte anchor (an RSA modulus, e = 65537) verifies the host redirector certificate's signature.</summary>
    private static async Task<string?> VerifyAnchorAsync(string host, byte[] anchor)
    {
        byte[]? der = null;
        try
        {
            using var client = new TcpClient();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            await client.ConnectAsync(host, 42230, timeout.Token);
            // Reads the certificate only; it is accepted below solely if the code's anchor signed it.
            using var ssl = new System.Net.Security.SslStream(client.GetStream(), false, (_, certificate, _, _) => { der = certificate?.GetRawCertData(); return true; });
            await ssl.AuthenticateAsClientAsync(new System.Net.Security.SslClientAuthenticationOptions { TargetHost = "spring18.gosredirector.ea.com" }, timeout.Token);
        }
        catch (Exception error) when (error is IOException or SocketException or OperationCanceledException or System.Security.Authentication.AuthenticationException)
        {
            if (der is null) return $"Could not read the redirector certificate from {host}:42230 ({error.Message}).";
        }
        if (der is null) return $"{host}:42230 sent no certificate.";
        try
        {
            var reader = new System.Formats.Asn1.AsnReader(der, System.Formats.Asn1.AsnEncodingRules.DER).ReadSequence();
            byte[] tbs = reader.ReadEncodedValue().ToArray();
            reader.ReadSequence();
            byte[] signature = reader.ReadBitString(out _);
            using var rsa = System.Security.Cryptography.RSA.Create(new System.Security.Cryptography.RSAParameters { Modulus = anchor, Exponent = [1, 0, 1] });
            bool ok = rsa.VerifyData(tbs, signature, System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1);
            return ok ? null : "The code's trust anchor does not belong to this host (its redirector certificate was signed by a different CA). Ask the host for the current code.";
        }
        catch (Exception error) when (error is System.Formats.Asn1.AsnContentException or System.Security.Cryptography.CryptographicException)
        {
            return "The host's redirector certificate could not be checked: " + error.Message;
        }
    }

    /// <summary>Client-pack Resolve-LaunchMethod: an EA app install is started through the EA app; anything else directly.</summary>
    private (string Method, string Reason) ResolveLaunchMethod()
    {
        string folder = Path.GetDirectoryName(GamePath)!;
        foreach (string marker in new[] { "anadius64.dll", "anadius32.dll", "anadius.cfg" })
            if (File.Exists(Path.Combine(folder, marker))) return ("direct", $"an emulated copy ({marker}); the Origin bootstrap bypass is not applied");
        if (Directory.Exists(Path.Combine(folder, "_crack"))) return ("direct", "an emulated copy (_crack); the Origin bootstrap bypass is not applied");
        if (File.Exists(Path.Combine(folder, "__Installer", "installerdata.xml")) && File.Exists(EaLauncherPath)) return ("ea-app", "an EA app install");
        return ("direct", "no EA app install markers");
    }

    private static string EaLauncherPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Electronic Arts", "EA Desktop", "EA Desktop", "EALauncher.exe");

    /// <summary>FIFA 21 processes that are not this launcher's to follow: another launcher's games and, during a launch,
    /// the games that were already running before it.</summary>
    private HashSet<int> foreignGames = [];

    /// <summary>The newest FIFA 21 process this launcher may follow (never another launcher's game).</summary>
    private Process? NewestGame() =>
        Process.GetProcessesByName("FIFA21").Concat(Process.GetProcessesByName("FIFA21_Trial"))
            .Where(p => !foreignGames.Contains(p.Id) && !InstanceRegistry.Current.OthersPids(InstanceRegistry.Fifa21GamePrefix).Contains(p.Id))
            .Where(p => { try { return !p.HasExited; } catch (Exception e) when (e is InvalidOperationException or Win32Exception) { return false; } })
            .OrderByDescending(p => { try { return p.StartTime; } catch (Exception e) when (e is InvalidOperationException or Win32Exception) { return DateTime.MinValue; } })
            .FirstOrDefault();

    private static bool Running(int pid)
    {
        try { using Process p = Process.GetProcessById(pid); return !p.HasExited; }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    private static bool TrustPatched(string text) =>
        text.Contains("[SUCCESS] Patched", StringComparison.Ordinal) && Regex.IsMatch(text, @"\[(PATCHED|ALREADY)\].*GOS 2015 Certificate Authority");

    /// <summary>Invoke-TrustPatchUntilReady: the Aurora21 server's trust-patch on the newest FIFA 21 process, every 2 s for 60 s.</summary>
    private async Task<(int Pid, string Output)?> TrustPatchUntilReadyAsync(string trustAnchors, int pid)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(60);
        (int, string)? latest = null;
        string runtime = Path.Combine(DataRoot, "trust-runtime");
        do
        {
            int target = pid > 0 ? pid : NewestGame()?.Id ?? 0;
            if (target == 0) { await Task.Delay(1000); continue; }
            var start = new ProcessStartInfo(ServerExe)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(ServerExe)!,
            };
            foreach (string argument in new[] { "trust-patch", "--pid", target.ToString(System.Globalization.CultureInfo.InvariantCulture), "--skip-origin", "--trust-anchors", trustAnchors })
                start.ArgumentList.Add(argument);
            foreach ((string key, string value) in ServerEnvironment()) start.Environment[key] = value;
            start.Environment["ULTIMATETEAM_RUNTIME_ROOT"] = runtime;
            start.Environment["ULTIMATETEAM21_USER_CONFIG_ROOT"] = Path.Combine(runtime, "config");
            start.Environment["ULTIMATETEAM_CERTIFICATE_ROOT"] = TrustRoot;   // EA's original modulus (public)
            using var process = Process.Start(start)!;
            Task<string> output = process.StandardOutput.ReadToEndAsync(), errors = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            string text = (await output) + (await errors);
            AppendLog(Path.Combine(LogsRoot, "trust-patch.log"), $"PID {target}\n{text}");
            latest = (target, text);
            if (TrustPatched(text)) return latest;
            pid = 0;
            await Task.Delay(2000);
        } while (DateTime.UtcNow < deadline);
        return latest;
    }

    /// <summary>Invoke-LocalAuthBridge (local mode): a fresh one-time code reaches FIFA only through the helper's stdin.</summary>
    private async Task<string?> RunAuthBridgeAsync(int pid)
    {
        string log = Path.Combine(LogsRoot, "auth-bridge.log");
        byte[] bytes = System.Security.Cryptography.RandomNumberGenerator.GetBytes(20);
        string code = Convert.ToHexString(bytes).ToLowerInvariant();
        Array.Clear(bytes);
        var start = new ProcessStartInfo(AuthBridgeExe)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            WorkingDirectory = Path.GetDirectoryName(AuthBridgeExe)!,
        };
        foreach (string argument in new[] { "--pid", pid.ToString(System.Globalization.CultureInfo.InvariantCulture), "--game", GamePath, "--fut-code-stdin", "--log", log })
            start.ArgumentList.Add(argument);
        // Never added to the job and never killed: it may be completing or rolling back its in-memory change.
        using var helper = Process.Start(start)!;
        try { await helper.StandardInput.WriteLineAsync(code); } finally { helper.StandardInput.Close(); code = ""; }
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try { await helper.WaitForExitAsync(limit.Token); }
        catch (OperationCanceledException) { return $"The auth bridge did not finish within 60 seconds (PID {helper.Id} left running). See auth-bridge.log."; }
        string text = ReadShared(log);
        return helper.ExitCode == 0 && Regex.IsMatch(text, @"(?m)^\[(READY|ALREADY)\]") ? null
            : $"The auth bridge did not confirm readiness (exit {helper.ExitCode}): {text.Split('\n').LastOrDefault(l => l.StartsWith("[ERROR]", StringComparison.Ordinal))?.Trim() ?? "see auth-bridge.log"}";
    }

    private void AppendLog(string path, string text)
    {
        try { File.AppendAllText(path, $"--- {DateTime.Now:yyyy-MM-dd HH:mm:ss}{Environment.NewLine}{text}{Environment.NewLine}"); } catch (IOException) { }
    }

    /// <summary>Runs the server's supported repair-db maintenance against this host's club database.</summary>
    public async Task<ToolStep> RepairDatabaseAsync()
    {
        if (IsHostRunning)
            return new("FIFA 21 club database", "Stop hosting FIFA 21 before repairing its database. The current session was left running.", null);
        Directory.CreateDirectory(HostHome);
        (int code, string output) = await RunServerCommandAsync(["repair-db", "--apply"], ServerEnvironment(), TimeSpan.FromMinutes(5));
        if (code != 0)
        {
            string reason = Tail(output, 4);
            string detail = code < 0 ? "Database repair timed out." : $"Database repair failed (exit {code}).";
            if (reason.Length > 0) detail += " " + reason;
            Log(detail);
            return new("FIFA 21 club database", detail, false);
        }

        try
        {
            JsonObject? result = JsonNode.Parse(output.Trim()) as JsonObject;
            long mismatches = result?["mismatchedSquadPlayers"]?.GetValue<long>() ?? 0;
            string status = result?["status"]?.GetValue<string>() ?? "ready";
            string detail = mismatches == 0
                ? $"Database maintenance completed ({status}); no squad/card mismatches remain."
                : $"Database maintenance completed ({status}), but {mismatches} squad/card mismatch(es) remain. Send the FIFA 21 host log for help.";
            Log("FIFA 21 club database repair: " + detail);
            return new("FIFA 21 club database", detail, mismatches == 0);
        }
        catch (System.Text.Json.JsonException)
        {
            string detail = "Database maintenance completed, but its status response could not be read: " + Tail(output, 2);
            Log(detail);
            return new("FIFA 21 club database", detail, null);
        }
    }

    /// <summary>
    /// Alt+Tab during an online match (owner, 2026-10-27): the server no longer ends the game on focus loss (blaze.json
    /// FIFA_SETTING_ENABLE_ALT_TAB_DISCONNECTS 0), but in exclusive fullscreen Alt+Tab minimises FIFA, which stops it and
    /// freezes its lockstep opponent. A borderless window keeps running in the background, so the game starts in one.
    /// </summary>
    private void UseBorderlessWindow()
    {
        string ini = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "FIFA 21", "fifasetup.ini");
        try
        {
            if (!File.Exists(ini)) return;   // FIFA writes it on its first start; the next start uses it.
            string[] lines = File.ReadAllLines(ini);
            var want = new Dictionary<string, string> { ["FULLSCREEN"] = "0", ["WINDOWED_BORDERLESS"] = "1" };
            var seen = new HashSet<string>();
            string[] changed = lines.Select(line =>
            {
                string key = line.Split('=')[0].Trim();
                return want.TryGetValue(key, out string? value) && seen.Add(key) ? $"{key} = {value}" : line;
            }).Concat(want.Keys.Except(seen).Select(key => $"{key} = {want[key]}")).ToArray();
            if (changed.SequenceEqual(lines)) return;
            File.WriteAllLines(ini, changed, new UTF8Encoding(true));   // FIFA's own file starts with a BOM
            Log("FIFA 21 display set to a borderless window (fifasetup.ini) so Alt+Tab keeps the match running.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Log($"Could not set FIFA 21 to a borderless window ({error.Message}); Alt+Tab in exclusive fullscreen pauses the match.");
        }
    }

    /// <summary>Records a FIFA 21 process as this launcher's game (and, for a same-PC guest, as the one to route to its player).</summary>
    private void OwnGame(int pid)
    {
        InstanceRegistry.Current.Claim(InstanceRegistry.Fifa21GamePrefix + pid);
        if (IsSamePcGuest) InstanceRegistry.Current.Claim(InstanceRegistry.Fifa21SamePcGamePrefix + pid);
        Log($"Tracking FIFA21.exe PID {pid} as this launcher's {PlayRole} game{(IsSamePcGuest ? " (same-PC guest: routed to its own player)" : "")}.");
    }

    private async Task LaunchAndObserveAsync(bool isHost, string trustAnchors)
    {
        // Games another launcher runs are never this launcher's to check, patch or follow.
        foreignGames = [];
        if (NewestGame() is { } stray)
            StepFail("FIFA 21", $"FIFA 21 (PID {stray.Id}) is already running and no other Anti Grind launcher owns it. Close it so it starts with the online routing, then press the button again.");
        foreignGames = Process.GetProcessesByName("FIFA21").Concat(Process.GetProcessesByName("FIFA21_Trial")).Select(p => p.Id).ToHashSet();
        if (foreignGames.Count > 0) Log($"Other launchers' FIFA 21 games left alone: PID {string.Join(", ", foreignGames)}.");
        if (!File.Exists(AuthBridgeExe) || !File.Exists(Path.Combine(TrustRoot, "gos2015-original-modulus.bin")))
            StepFail("FIFA 21", "The original FIFA 21 trust/auth files are missing from this launcher build. Download the complete launcher again.");
        while (localConnections.TryDequeue(out _)) { }
        ForwardConnected = port => localConnections.Enqueue((DateTime.UtcNow, port));
        string redirectorLog = Path.Combine(LogsRoot, "host-redirector.log");
        int redirectorBaseline = ReadShared(redirectorLog).Split('\n').Count(line => line.Contains("[TLS] TCP client", StringComparison.Ordinal));

        (string method, string reason) = ResolveLaunchMethod();
        SteamLaunch.Target? steam = null;
        bool steamRunning = SteamLaunch.IsSteamRunning();
        if (LaunchViaSteam)
        {
            // Resolved before anything starts, so a missing Steam or shortcut fails cleanly.
            (steam, string? problem) = SteamLaunch.Resolve(21, GamePath);
            if (steam is null) StepFail("FIFA 21", problem!);
            (method, reason) = ("steam", "through " + steam.Description + (steamRunning ? "" : "; Steam is starting first"));
        }
        UseBorderlessWindow();
        Step("FIFA 21", null, $"starting the game ({reason})");
        try
        {
            if (steam is not null)
            {
                if (SteamLaunch.Start(steam) is { } startProblem) StepFail("FIFA 21", startProblem);
            }
            else if (method == "ea-app")
                Process.Start(new ProcessStartInfo(EaLauncherPath, "origin2://game/launch/?offerIds=195853&authCode=&cmdParams=") { UseShellExecute = false })?.Dispose();
            else
                Process.Start(new ProcessStartInfo(GamePath) { WorkingDirectory = Path.GetDirectoryName(GamePath)!, UseShellExecute = true })?.Dispose();
            gameLaunched = true;
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException) { StepFail("FIFA 21", "Could not start FIFA 21: " + error.Message); return; }
        // Steam may have to start and sign in first.
        int appearSeconds = steam is not null && !steamRunning ? 240 : 180;
        DateTime appear = DateTime.UtcNow.AddSeconds(appearSeconds);
        Process? first;
        while ((first = NewestGame()) is null)
        {
            if (DateTime.UtcNow > appear)
                StepFail("FIFA 21", steam is not null
                    ? $"Steam did not start FIFA21.exe within {appearSeconds} seconds. Check that Steam is signed in and that {steam.Description} starts the game."
                    : $"FIFA21.exe did not start within {appearSeconds} seconds.");
            await Task.Delay(200);
        }
        OwnGame(first.Id);
        Step("FIFA 21", true, $"FIFA21.exe is running in {PlayRole} mode (PID {first.Id}; {reason}).");

        int target = 0, handovers = 0;
        while (true)
        {
            Step("Trust patch", null, "applying the Anti Grind trust patch to the running game (memory only)");
            var patch = await TrustPatchUntilReadyAsync(trustAnchors, target);
            if (patch is not { } done || !TrustPatched(done.Output))
            {
                StepFail("Trust patch", "The original trust patch did not succeed; see trust-patch.log in the log folder. " +
                                        (patch is { } p ? p.Output.Split('\n').LastOrDefault(l => l.Contains("[ERROR]", StringComparison.Ordinal) || l.Contains("[SKIP]", StringComparison.Ordinal))?.Trim() : ""));
                return;
            }
            Step("Trust patch", true, $"GOS 2015 trust anchor of this session installed in FIFA21.exe PID {done.Pid} (memory only; Origin bootstrap left untouched)");

            Step("Auth bridge", null, "starting AntiRevival21-LocalAuthBridge with a one-time local code");
            string? bridgeError = await RunAuthBridgeAsync(done.Pid);
            if (bridgeError is not null && (method == "direct" || Running(done.Pid))) StepFail("Auth bridge", bridgeError);
            if (bridgeError is null) Step("Auth bridge", true, $"local sign-in bridge ready in FIFA21.exe PID {done.Pid}");

            if (bridgeError is null && !HostsRouting.Fifa21.IsInstalled())
            {
                Step("Hosts routing", null, "waiting for Windows administrator approval to add the 4 FIFA 21 redirector entries");
                string? problem = await HostsRouting.Fifa21.InstallAsync();
                if (problem is not null) StepFail("Hosts routing", problem);
            }
            if (bridgeError is null) { HostsRouting.Fifa21.Use(); Step("Hosts routing", true, "the four spring18.gosredirector names point to this PC (127.0.0.1)"); }

            // Wait-GameHandover: watch 30 s; if the patched process went, follow its replacement (up to 3 times).
            DateTime settle = DateTime.UtcNow.AddSeconds(30);
            while (DateTime.UtcNow < settle && Running(done.Pid)) await Task.Delay(500);
            if (Running(done.Pid)) break;
            Process? next = null;
            DateTime replacement = DateTime.UtcNow.AddSeconds(120);
            while (DateTime.UtcNow < replacement && ((next = NewestGame()) is null || next.Id == done.Pid)) await Task.Delay(500);
            if (next is null || next.Id == done.Pid) StepFail("FIFA 21", $"FIFA 21 (PID {done.Pid}) closed during start-up and no new FIFA 21 followed within 2 minutes.");
            if (++handovers > 3) StepFail("FIFA 21", "FIFA 21 kept handing over to new processes during start-up.");
            OwnGame(next.Id);
            Step("FIFA 21", true, $"FIFA 21 handed over from PID {done.Pid} to PID {next.Id}; patching the new process");
            target = next.Id;
        }

        Step("Game connection", null, "waiting for FIFA 21 to contact the redirector (up to 3 minutes)");
        DateTime deadline = DateTime.UtcNow.AddMinutes(3);
        DateTime? redirectorAt = null;
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(1000);
            int gamePid = NewestGame()?.Id ?? 0;
            bool SawPort(int port) => localConnections.Any(c => c.Port == port) || (IsSamePcGuest && gamePid > 0 && LocalConnections.Reached(gamePid, port));
            bool sawRedirector = SawPort(42230)
                || (isHost && ReadShared(redirectorLog).Split('\n').Count(line => line.Contains("[TLS] TCP client", StringComparison.Ordinal)) > redirectorBaseline);
            if (sawRedirector && redirectorAt is null)
            {
                redirectorAt = DateTime.UtcNow;
                Step("Game connection", null, "FIFA 21 opened the TLS redirector; waiting to see whether it continues to Blaze");
            }
            if (SawPort(44321))
            {
                Step("Game connection", true, "FIFA 21 passed the redirector TLS and connected to Blaze through 127.0.0.1");
                return;
            }
            if (redirectorAt is { } at && DateTime.UtcNow - at > TimeSpan.FromSeconds(45))
                StepFail("Game connection",
                    "FIFA 21 opened the redirector but never continued to Blaze although the trust patch reported success. " +
                    "See trust-patch.log and host-redirector.log in the log folder.");
            if (NewestGame() is null && DateTime.UtcNow > deadline.AddMinutes(-2.5))
                StepFail("Game connection", redirectorAt is null
                    ? "FIFA 21 closed before it contacted the redirector."
                    : "FIFA 21 opened the redirector, did not complete the TLS handshake, and then closed (the redirector log shows no negotiated session).");
        }
        StepFail("Game connection", redirectorAt is null
            ? "FIFA 21 did not contact the redirector within 3 minutes (check that EA App is signed in and FIFA reached its online menu)."
            : "FIFA 21 did not continue past the redirector within 3 minutes.");
    }

    /// <summary>
    /// Router step for LAN hosting: finds the UPnP router, reads its internet address, checks it against the address the
    /// internet actually sees (STUN), and forwards the required services plus as many complete gameplay relay port pairs
    /// as the router accepts. A match uses a pair, so a later rejected port only lowers simultaneous-match capacity.
    /// </summary>
    private async Task<(bool Mapped, IPAddress? PublicIp, string Reason)> MapRouterAsync(HostAddressOption lan)
    {
        await CleanupLeftoverMappingsAsync(lan.Address);
        Step("Router (UPnP)", null, "looking for your router and checking how the internet reaches it");
        var lanIp = IPAddress.Parse(lan.Address);
        Task<IPAddress?> internetSees = NatDiagnosis.InternetAddressAsync(lanIp, TimeSpan.FromSeconds(2));
        gateway = await UpnpGateway.DiscoverAsync(TimeSpan.FromSeconds(3), lanIp);
        UpnpGateway.WanReport wan = gateway is null ? new(null, "") : await gateway.ReadWanAsync();
        IPAddress? routerPage = NatDiagnosis.GatewayFor(lanIp);
        NatReport nat = NatDiagnosis.Classify(gateway?.RouterName, wan.Address, wan.Detail, await internetSees, routerPage, lan.Address, ForwardPorts);
        Log($"Router diagnosis: {nat.Verdict} — router WAN {wan.Address?.ToString() ?? "none"} ({wan.Detail}); {nat.Message}");
        if (gateway is null || !nat.TryMapping || nat.Advertise is null)
        {
            Warn("Router (UPnP)", nat.Message);
            return (false, null, nat.Message);
        }
        IPAddress external = nat.Advertise;
        UpnpGateway router = gateway;
        Step("Router (UPnP)", null, $"forwarding FIFA 21 services and gameplay relay ports to {router.LocalAddress} for this session");

        async Task<string?> EnsureMappingAsync(UpnpGateway.Mapping mapping, List<UpnpGateway.Mapping>? newlyCreated = null)
        {
            string? owner = await router.ExistingMappingClientAsync(mapping);
            if (owner is { Length: > 0 } && owner != router.LocalAddress.ToString() && await router.RemoveStaleMappingAsync(mapping, owner, TcpServices[0].Port))
            {
                Log($"Removed a stale Anti Grind router mapping {mapping.Protocol} {mapping.Port} that pointed at {owner} (no host answers there).");
                owner = null;
            }
            if (owner is { Length: > 0 } && owner != router.LocalAddress.ToString())
                return $"{mapping.Protocol} {mapping.Port} is already forwarded to {owner}; Anti Grind left it alone.";
            if (owner == router.LocalAddress.ToString()) return null;
            try
            {
                await router.AddMappingAsync(mapping, "Anti Revival FIFA 21");
                createdMappings.Add(mapping);
                newlyCreated?.Add(mapping);
                SaveMappings();
                return null;
            }
            catch (Exception error) when (error is InvalidOperationException or HttpRequestException or TaskCanceledException)
            {
                return $"{router.RouterName} refused {mapping.Protocol} {mapping.Port}: {error.Message}";
            }
        }

        async Task RemoveNewMappingsAsync(IEnumerable<UpnpGateway.Mapping> mappings)
        {
            bool changed = false;
            foreach (UpnpGateway.Mapping mapping in mappings)
            {
                if (!createdMappings.Remove(mapping)) continue;
                await router.DeleteMappingAsync(mapping);
                changed = true;
            }
            if (changed) SaveMappings();
        }

        string? problem = null;
        foreach (UpnpGateway.Mapping mapping in RequiredBaseMappings())
        {
            problem = await EnsureMappingAsync(mapping);
            if (problem is not null) break;
            if (!await router.VerifyMappingAsync(mapping))
            {
                problem = $"{router.RouterName} accepted {mapping.Protocol} {mapping.Port} but did not keep the mapping.";
                break;
            }
        }
        if (problem is not null)
        {
            await RemoveMappingsAsync();
            string reason = NatDiagnosis.ManualForwarding(problem, routerPage, lan.Address, ForwardPorts);
            Warn("Router (UPnP)", reason);
            return (false, null, reason);
        }

        var mappedRelayPorts = new HashSet<int>();
        string? relayProblem = null;
        for (int first = RelayPortStart; first + 1 <= RelayPortEnd; first += 2)
        {
            var newlyCreatedPair = new List<UpnpGateway.Mapping>();
            foreach (int port in new[] { first, first + 1 })
            {
                var mapping = new UpnpGateway.Mapping("UDP", port);
                relayProblem = await EnsureMappingAsync(mapping, newlyCreatedPair);
                if (relayProblem is null && !await router.VerifyMappingAsync(mapping))
                    relayProblem = $"{router.RouterName} accepted UDP {port} but did not keep the mapping.";
                if (relayProblem is not null) break;
                mappedRelayPorts.Add(port);
            }
            if (relayProblem is not null)
            {
                // A match uses both ports. Drop a newly-created half-pair and retain earlier verified pairs.
                await RemoveNewMappingsAsync(newlyCreatedPair);
                break;
            }
        }

        int mappedRelayEnd = Fifa21RelayPortPlan.ContiguousMappedEnd(RelayPortStart, RelayPortEnd, mappedRelayPorts);
        int matchCapacity = Fifa21RelayPortPlan.MatchCapacity(RelayPortStart, mappedRelayEnd);
        if (matchCapacity == 0)
        {
            await RemoveMappingsAsync();
            string reason = NatDiagnosis.ManualForwarding((relayProblem ?? $"{router.RouterName} accepted the port mappings but did not keep the first gameplay relay pair.") +
                            $" FIFA 21 needs at least one complete UDP relay pair ({RelayPortStart}-{RelayPortStart + 1}).", routerPage, lan.Address, ForwardPorts);
            Warn("Router (UPnP)", reason);
            return (false, null, reason);
        }

        relayPortEndForSession = mappedRelayEnd;
        string relaySummary = relayProblem is null
            ? $"all {matchCapacity} gameplay relay pair(s) are mapped"
            : $"the router stopped at {relayProblem}; UDP {RelayPortStart}-{mappedRelayEnd} supports {matchCapacity} simultaneous match(es)";
        Step("Router (UPnP)", true, $"{nat.Message} Required service mappings and {relaySummary}. A remote guest connection still needs to be tested.");
        return (true, external, relayProblem ?? "");
    }

    /// <summary>A step that did not succeed but does not stop the session (shown as WARNING, not FAILED).</summary>
    private void Warn(string name, string detail)
    {
        int index = steps.FindIndex(s => s.Name == name);
        var row = new ServiceCheck(name, false, false, detail);
        if (index >= 0) steps[index] = row; else steps.Add(row);
        PlaySteps = steps.ToList();
        Log($"[{PlayRole}] {name}: WARNING — {detail}");
        StateChanged?.Invoke();
    }

    public const string RouterFallbackReason = "The Router (UPnP) step above shows what is wrong and how to fix it, step by step.";

    /// <summary>The ports a router must forward to this PC for internet guests (shown in the router fix steps).</summary>
    public static string ForwardPorts =>
        $"TCP {string.Join(", ", TcpServices.Select(s => s.Port))}, UDP {QosUdpPort} and UDP {RelayPortStart}-{RelayPortEnd}";

    /// <summary>The mappings this launcher created, with its instance id as owner, so no other launcher removes them.</summary>
    private void SaveMappings()
    {
        InstanceRegistry.Current.Claim(InstanceRegistry.UpnpFifa21);
        SaveSettings(s =>
        {
            s["upnpMappings"] = new JsonArray(createdMappings.Select(m => (JsonNode)new JsonObject { ["protocol"] = m.Protocol, ["port"] = m.Port }).ToArray());
            s["upnpOwner"] = InstanceRegistry.Current.Id;
        });
    }

    private async Task RemoveMappingsAsync()
    {
        if (gateway is not null) foreach (UpnpGateway.Mapping mapping in createdMappings.ToList()) await gateway.DeleteMappingAsync(mapping);
        if (createdMappings.Count > 0) Log($"Removed {createdMappings.Count} router mappings created by this launcher.");
        bool owned = createdMappings.Count > 0 || LoadSettings()["upnpOwner"]?.GetValue<string>() == InstanceRegistry.Current.Id;
        createdMappings.Clear();
        InstanceRegistry.Current.Release(InstanceRegistry.UpnpFifa21);
        // Only this launcher's own record is cleared; another running host's record stays.
        if (owned) SaveSettings(s => { s.Remove("upnpMappings"); s.Remove("upnpOwner"); });
    }

    private async Task CleanupLeftoverMappingsAsync(string lanAddress)
    {
        JsonObject settings = LoadSettings();
        if (settings["upnpMappings"] is not JsonArray saved || saved.Count == 0) return;
        if (InstanceRegistry.Current.MappingsOwnedByOtherLive(settings, InstanceRegistry.UpnpFifa21))
        {
            Log($"Router mappings recorded by another running launcher ({settings["upnpOwner"]?.GetValue<string>() ?? "unknown"}) were left alone: they belong to its live session.");
            return;
        }
        UpnpGateway? router = await UpnpGateway.DiscoverAsync(TimeSpan.FromSeconds(3), IPAddress.Parse(lanAddress));
        if (router is null) return;
        int removed = 0;
        foreach (JsonObject item in saved.OfType<JsonObject>())
        {
            var mapping = new UpnpGateway.Mapping(item["protocol"]?.GetValue<string>() ?? "", item["port"]?.GetValue<int>() ?? 0);
            if (await router.ExistingMappingClientAsync(mapping) == router.LocalAddress.ToString()) { await router.DeleteMappingAsync(mapping); removed++; }
        }
        SaveSettings(s => { s.Remove("upnpMappings"); s.Remove("upnpOwner"); });
        if (removed > 0) Log($"Removed {removed} router mappings left by a launcher that is no longer running.");
    }

    public async Task CleanupAfterCrashAsync()
    {
        try
        {
            if (IsHostRunning) return;
            HostAddressOption? lan = Fifa20OnlineManager.GetAddressOptions().FirstOrDefault();
            if (lan is not null) await CleanupLeftoverMappingsAsync(lan.Address);
        }
        catch (Exception error) { Log("Leftover router mapping cleanup failed: " + error.Message); }
    }

    /// <summary>Stop: endpoints, host (server, redirector, database), router mappings and (optionally) the hosts entries.</summary>
    public async Task<string> StopPlayAsync()
    {
        string? problem = await StopPlayCoreAsync(removeRouting: true);
        return problem ?? "Stopped. FIFA 21 services are shut down, router mappings removed and the hosts file restored.";
    }

    private async Task<string?> StopPlayCoreAsync(bool removeRouting)
    {
        // Save this player's club to this PC before the host or the connection goes away.
        await SaveClubNowAsync(final: true);
        if (IsGuestConnected) Disconnect();
        if (IsHostRunning) await StopHostAsync();
        await RemoveMappingsAsync();
        SessionInternet = false;
        SessionCode = "";
        string? problem = removeRouting ? await HostsRouting.Fifa21.RemoveAsync() : null;
        if (removeRouting && HostsRouting.Fifa21.LastKeptReason is { } kept) Log(kept);
        if (removeRouting) { steps.Clear(); PlaySteps = []; PlayRole = ""; StateChanged?.Invoke(); }
        return problem;
    }

    /// <summary>Launcher exit: closes the Guest endpoints and stops the host (server, redirector, database).</summary>
    public void Shutdown()
    {
        if (clubEndpoint is not null)
            try { Task.Run(() => SaveClubNowAsync(final: true)).Wait(TimeSpan.FromSeconds(30)); } catch (AggregateException) { }
        forwarder?.Dispose();
        forwarder = null;
        if (IsHostRunning || redirectorProcess is { HasExited: false })
        {
            hostStopRequested = true;
            Log("Launcher closing: stopping the FIFA 21 host.");
            // Run off the UI thread so the awaits inside cannot deadlock on the dispatcher.
            try { Task.Run(() => StopProcessesAsync(ServerEnvironment())).Wait(TimeSpan.FromSeconds(30)); } catch (AggregateException) { }
        }
        if (createdMappings.Count > 0)
        {
            try { Task.Run(RemoveMappingsAsync).Wait(TimeSpan.FromSeconds(15)); } catch (AggregateException) { }
        }
        if (IsAdminServerRunning)
        {
            Log("Launcher closing: stopping the Admin Panel server.");
            try { Task.Run(StopAdminServerAsync).Wait(TimeSpan.FromSeconds(30)); } catch (AggregateException) { }
        }
    }

    public void Dispose()
    {
        Shutdown();
        job.Dispose();
    }
}
