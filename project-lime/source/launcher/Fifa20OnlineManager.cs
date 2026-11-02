using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace AntiRevival.Launcher;

internal sealed record GuestPass(string Username, string DisplayName, string ClubName, bool Enabled, long CreatedAt);

internal sealed record SavedHost(string Name, string Address, int Port, string Pin, string? ProtectedPass)
{
    public override string ToString() => $"{Name}  ({Address})";
}

/// <summary>
/// The existing join code, AR20:&lt;ip&gt;[,&lt;ip&gt;…]:&lt;port&gt;:&lt;pin&gt;[:&lt;pass&gt;:&lt;secret&gt;], or a bare IPv4 address.
/// A host lists every address it can be reached on (LAN, router-forwarded public, relay); the Guest tries them in order.
/// </summary>
internal sealed record JoinTarget(IReadOnlyList<string> Hosts, int Port, string Pin, string? Username, string? Password)
{
    public string Host => Hosts[0];
    public bool HasPin => Pin.Length == 20;
    public bool HasPass => !string.IsNullOrEmpty(Username) && !string.IsNullOrEmpty(Password);

    /// <summary>The user part of a host's account code: sign in as a chosen account name with the host's account token.</summary>
    public const string AccountUser = "~account";

    /// <summary>A host account code (AR20:…:~account:&lt;token&gt;): the joining launcher chooses the account.</summary>
    public bool IsAccountCode => Username == AccountUser && Password is { Length: 48 };

    /// <summary>The account name to sign in as with an account code.</summary>
    public string? Account { get; init; }

    /// <summary>An optional player-entered address to probe before the invite's normal address list.</summary>
    public string? PreferredHost { get; init; }

    public JoinTarget(string host, int port, string pin, string? username, string? password) : this([host], port, pin, username, password) { }

    public JoinTarget WithHost(string host) => this with { Hosts = [host] };

    public static JoinTarget Parse(string text)
    {
        text = (text ?? "").Trim();
        if (IPAddress.TryParse(text, out IPAddress? bare))
        {
            if (bare.AddressFamily != AddressFamily.InterNetwork) throw new FormatException("Enter an IPv4 address, for example 192.168.1.20.");
            return new JoinTarget(bare.ToString(), Fifa20OnlineManager.BridgePort, "", null, null);
        }
        string[] parts = text.Split(':');
        if (parts.Length is not (4 or 6) || parts[0] != "AR20")
            throw new FormatException("Paste the join code from the Host (it starts with AR20:).");
        var hosts = new List<string>();
        foreach (string item in parts[1].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!IPAddress.TryParse(item, out IPAddress? address) || address.AddressFamily != AddressFamily.InterNetwork || item.Count(c => c == '.') != 3)
                throw new FormatException($"The join code contains an invalid IPv4 address ({item}).");
            hosts.Add(address.ToString());
        }
        if (hosts.Count == 0 || hosts.Count > 8) throw new FormatException("The join code must contain 1 to 8 host addresses.");
        if (!int.TryParse(parts[2], out int port) || port is < 1 or > 65535)
            throw new FormatException("The join code's port is invalid.");
        if (parts[3].Length != 20 || !parts[3].All(Uri.IsHexDigit))
            throw new FormatException("The join code's certificate pin is invalid.");
        return parts.Length == 6
            ? new JoinTarget(hosts.Distinct().ToList(), port, parts[3].ToLowerInvariant(), parts[4], parts[5])
            : new JoinTarget(hosts.Distinct().ToList(), port, parts[3].ToLowerInvariant(), null, null);
    }

    public string ToCode(bool includePass) => includePass && HasPass
        ? $"AR20:{string.Join(",", Hosts)}:{Port}:{Pin}:{Username}:{Password}"
        : $"AR20:{string.Join(",", Hosts)}:{Port}:{Pin}";
}
internal enum HostState { Stopped, Starting, Running, Degraded, Stopping, Failed }
internal enum GuestState { Disconnected, Checking, Reachable, Connecting, Connected, Failed }
internal enum OnlineRole { None, Host, Guest }

internal sealed class ToolResult
{
    public required int ExitCode { get; init; }
    public required JsonObject Json { get; init; }
    public bool Ok => Json["ok"]?.GetValue<bool>() == true;
    public string Error => Json["error"]?.GetValue<string>() ?? "";
    public IReadOnlyList<ServiceCheck> Checks => (Json["checks"] as JsonArray ?? [])
        .OfType<JsonObject>()
        .Select(item => new ServiceCheck(
            item["name"]?.GetValue<string>() ?? "?",
            item["required"]?.GetValue<bool>() ?? true,
            item["ok"]?.GetValue<bool>() ?? false,
            item["detail"]?.GetValue<string>() ?? ""))
        .ToList();
}

/// <summary>
/// FIFA 20 Online: Host mode runs the bundled community backend on this PC,
/// Guest mode signs in to a Host with a host-issued guest pass and runs the local bridge.
/// Guests reach the host on its LAN address, a router-forwarded public address (UPnP) or an optional relay.
/// Host & Play and Join & Play launch the game after the client bridge is ready and report whether it reaches Blaze.
/// </summary>
internal sealed class Fifa20OnlineManager : IDisposable
{
    public const int BridgePort = 44322;
    public const int QosUdpPort = 17502;
    public const int RelayPortStart = 31000;
    public const int RelayPortEnd = 31019;
    public const string FirewallGroup = "Anti Revival FIFA 20 Host";

    public const string GameLaunchBlocker =
        "FIFA 20 is connected only after its redirector TLS handshake and Blaze connection are observed. " +
        "Host & Play and Join & Play run the bundled trust step in memory; a passing bridge or relay check alone " +
        "does not prove the game connected. Check the Trust patch and Game connection rows and their logs.";

    /// <summary>Standard FIFA-facing ports the guest bridge listens on (127.0.0.1).</summary>
    private static readonly (string Name, int Port)[] GuestBridgePorts =
        [("TLS redirector", 42230), ("Blaze", 44321), ("FUT TLS", 443), ("FUT HTTP", 8085), ("QoS HTTP", 17502), ("EASW", 42232)];

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string runtimeRoot;
    private readonly string dataRoot;
    private readonly string settingsPath;
    private readonly ChildProcessJob job = new();
    private readonly object logLock = new();
    private Process? hostProcess;
    private Process? guestProcess;
    private bool hostStopRequested;
    private bool guestStopRequested;

    public Fifa20OnlineManager(string runtimeRoot)
    {
        this.runtimeRoot = runtimeRoot;
        dataRoot = AppPaths.Fifa20Online;
        settingsPath = Path.Combine(dataRoot, "settings.json");
        Directory.CreateDirectory(LogsRoot);
    }

    public event Action? StateChanged;

    public string LogsRoot => Path.Combine(dataRoot, "logs");
    public string ActivityLogPath => Path.Combine(LogsRoot, "fifa20-online.log");
    public string HostServerLogPath => Path.Combine(LogsRoot, "host-server.log");
    public string GuestBridgeLogPath => Path.Combine(LogsRoot, "guest-bridge.log");
    private string HostHome => Path.Combine(dataRoot, "host");
    private string GuestHome => Path.Combine(dataRoot, "guest");
    private string HostPidPath => Path.Combine(HostHome, "host.pid.json");
    private string PythonPath => Path.Combine(runtimeRoot, "python", "python.exe");
    private string ToolPath => Path.Combine(runtimeRoot, "fifa20-online", "anti_revival_fifa20.py");
    /// <summary>The FIFA 20 server as one program (3.0.20, like FIFA 21's AntiRevival21-UltimateTeam-Server.exe).</summary>
    private string ServerProgramPath => Path.Combine(runtimeRoot, "fifa20-online", "AntiRevival20-Server.exe");

    public HostState HostState { get; private set; } = HostState.Stopped;
    public string HostStatusDetail { get; private set; } = "Not hosting.";
    public string HostAddress { get; private set; } = "";
    public string HostCode { get; private set; } = "";

    /// <summary>The code friends join with: any account name, signed in with this host's account token.</summary>
    public string HostAccountCode { get; private set; } = "";
    public IReadOnlyList<string> HostAddresses { get; private set; } = [];
    public IReadOnlyList<ServiceCheck> HostChecks { get; private set; } = [];

    public GuestState GuestState { get; private set; } = GuestState.Disconnected;
    public string GuestStatusDetail { get; private set; } = "Not connected.";
    public IReadOnlyList<ServiceCheck> GuestChecks { get; private set; } = [];
    public string GuestIdentity { get; private set; } = "";

    /// <summary>The persona name the host's server signed this PC's Online Client in as.</summary>
    public string SignedInName { get; private set; } = "";

    public bool IsHostRunning => hostProcess is { HasExited: false };
    public bool IsGuestRunning => guestProcess is { HasExited: false };

    // ------------------------------------------------------------------ settings

    /// <summary>Start FIFA 20 through Steam (its Non-Steam Game shortcut) instead of FIFA20.exe; FIFA 20's own setting.</summary>
    public bool LaunchViaSteam
    {
        get => LoadSettings()["launchViaSteam"]?.GetValue<bool>() == true;
        set => SaveSettings(settings => settings["launchViaSteam"] = value);
    }

    /// <summary>FIFA 20 account names for Host &amp; Play and Join &amp; Play (saved in FIFA 20's settings).</summary>
    public AccountProfiles Accounts => accounts ??= new AccountProfiles(LoadSettings, SaveSettings);
    private AccountProfiles? accounts;

    public JsonObject LoadSettings()
    {
        try
        {
            if (File.Exists(settingsPath) && JsonNode.Parse(File.ReadAllText(settingsPath)) is JsonObject settings)
                return settings;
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
        Directory.CreateDirectory(dataRoot);
        string temporary = settingsPath + ".tmp";
        File.WriteAllText(temporary, settings.ToJsonString(JsonOptions));
        File.Move(temporary, settingsPath, overwrite: true);
    }

    public string GamePath
    {
        get
        {
            string saved = LoadSettings()["fifa20GamePath"]?.GetValue<string>() ?? "";
            return File.Exists(saved) ? saved : DetectGamePath() ?? saved;
        }
    }

    /// <summary>The account names this player lists as friends (launcher friends, sent with every sign-in).</summary>
    public IReadOnlyList<string> Friends => (LoadSettings()["fifa20Friends"] as JsonArray ?? [])
        .Select(node => node?.GetValue<string>() ?? "").Where(name => name.Length > 0).ToList();

    public void SaveFriends(string text) => SaveSettings(settings => settings["fifa20Friends"] = new JsonArray(
        text.Split([',', ';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(name => System.Text.RegularExpressions.Regex.IsMatch(name, "^[A-Za-z0-9_.-]{3,16}$"))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(200).Select(name => (JsonNode?)JsonValue.Create(name)).ToArray()));

    public void SaveGamePath(string path)
    {
        path = Path.GetFullPath(path.Trim().Trim('"'));
        if (!File.Exists(path) || !string.Equals(Path.GetFileName(path), "FIFA20.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Select the main FIFA20.exe file.");
        SaveSettings(settings => settings["fifa20GamePath"] = path);
    }

    public static string? DetectGamePath()
    {
        var roots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        }.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase);
        string[] relative =
        [
            @"EA Games\FIFA 20\FIFA20.exe", @"Origin Games\FIFA 20\FIFA20.exe",
            @"Steam\steamapps\common\FIFA 20\FIFA20.exe",
        ];
        return roots.SelectMany(root => relative.Select(item => Path.Combine(root, item))).FirstOrDefault(File.Exists);
    }

    public IReadOnlyList<SavedHost> LoadSavedHosts()
    {
        if (LoadSettings()["savedHosts"] is not JsonArray hosts) return [];
        return hosts.OfType<JsonObject>().Select(item => new SavedHost(
                item["name"]?.GetValue<string>() ?? "Host",
                item["address"]?.GetValue<string>() ?? "",
                item["port"]?.GetValue<int>() ?? BridgePort,
                item["pin"]?.GetValue<string>() ?? "",
                item["pass"]?.GetValue<string>()))
            .Where(item => IPAddress.TryParse(item.Address, out _))
            .ToList();
    }

    /// <summary>Saves a host; the guest pass secret is protected with Windows DPAPI for this user.</summary>
    public void SaveHost(string name, JoinTarget target, bool rememberPass)
    {
        name = string.IsNullOrWhiteSpace(name) ? target.Host : name.Trim();
        string? protectedPass = rememberPass && target.HasPass
            ? Dpapi.Protect(target.Username + ":" + target.Password)
            : null;
        SaveSettings(settings =>
        {
            JsonArray hosts = settings["savedHosts"] as JsonArray ?? new JsonArray();
            foreach (JsonNode? existing in hosts.ToList())
                if (string.Equals(existing?["address"]?.GetValue<string>(), target.Host, StringComparison.Ordinal))
                    hosts.Remove(existing);
            hosts.Add(new JsonObject
            {
                ["name"] = name, ["address"] = target.Host, ["port"] = target.Port, ["pin"] = target.Pin, ["pass"] = protectedPass,
            });
            settings["savedHosts"] = hosts;
        });
        Log($"Saved host '{name}' ({target.Host}){(protectedPass is null ? "" : " with its guest pass (DPAPI-protected)")}.");
    }

    public void RemoveSavedHost(string address)
    {
        SaveSettings(settings =>
        {
            if (settings["savedHosts"] is JsonArray hosts)
                foreach (JsonNode? existing in hosts.ToList())
                    if (string.Equals(existing?["address"]?.GetValue<string>(), address, StringComparison.Ordinal))
                        hosts.Remove(existing);
        });
    }

    public static JoinTarget ToTarget(SavedHost host)
    {
        string? username = null, password = null;
        if (host.ProtectedPass is { Length: > 0 })
        {
            string? plain = Dpapi.Unprotect(host.ProtectedPass);
            int split = plain?.IndexOf(':') ?? -1;
            if (plain is not null && split > 0)
            {
                username = plain[..split];
                password = plain[(split + 1)..];
            }
        }
        return new JoinTarget(host.Address, host.Port, host.Pin, username, password);
    }

    // ------------------------------------------------------------------ network

    /// <summary>
    /// Physical LAN IPv4 addresses of this PC. Overlay/VPN adapters (ZeroTier, Hyper-V/WSL switches,
    /// TAP/TUN tunnels) are not used: guests reach the host on its LAN address, its router-forwarded
    /// public address (UPnP) or an optional relay.
    /// </summary>
    public static List<HostAddressOption> GetAddressOptions()
    {
        string[] virtualMarkers = ["ZeroTier", "Hyper-V", "vEthernet", "TAP", "TUN", "Wintun", "WireGuard", "VirtualBox", "VMware", "Loopback", "Bluetooth"];
        var options = new List<HostAddressOption>();
        foreach (NetworkInterface adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != OperationalStatus.Up || adapter.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                continue;
            if (virtualMarkers.Any(marker => adapter.Description.Contains(marker, StringComparison.OrdinalIgnoreCase) || adapter.Name.Contains(marker, StringComparison.OrdinalIgnoreCase)))
                continue;
            IPInterfaceProperties properties = adapter.GetIPProperties();
            bool routerAttached = properties.GatewayAddresses.Any(gateway => gateway.Address.AddressFamily == AddressFamily.InterNetwork && !gateway.Address.Equals(IPAddress.Any));
            foreach (UnicastIPAddressInformation unicast in properties.UnicastAddresses)
            {
                if (unicast.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                // A /32 or /31 address is a point-to-point VPN tunnel (no LAN behind it), whatever the adapter is called.
                if (unicast.PrefixLength >= 31) continue;
                byte[] b = unicast.Address.GetAddressBytes();
                bool privateLan = b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168);
                if (!privateLan) continue;
                options.Add(new HostAddressOption(unicast.Address.ToString(), unicast.PrefixLength, adapter.Name) { RouterAttached = routerAttached });
            }
        }
        // The adapter connected to the home router first: that is the address other PCs on the network can reach.
        return options.OrderByDescending(option => option.RouterAttached).ThenBy(option => option.Address, StringComparer.Ordinal).ToList();
    }

    /// <summary>This PC's addresses for the chosen network mode.</summary>
    public static List<HostAddressOption> GetAddressOptions(NetworkMode mode) => mode == NetworkMode.ZeroTier ? GetZeroTierOptions() : GetAddressOptions();

    /// <summary>IPv4 addresses ZeroTier One has assigned to this PC (adapters named or described "ZeroTier", connected).</summary>
    public static List<HostAddressOption> GetZeroTierOptions()
    {
        var options = new List<HostAddressOption>();
        foreach (NetworkInterface adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != OperationalStatus.Up) continue;
            if (!adapter.Description.Contains("ZeroTier", StringComparison.OrdinalIgnoreCase) && !adapter.Name.Contains("ZeroTier", StringComparison.OrdinalIgnoreCase)) continue;
            foreach (UnicastIPAddressInformation unicast in adapter.GetIPProperties().UnicastAddresses)
            {
                if (unicast.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                byte[] b = unicast.Address.GetAddressBytes();
                if (b[0] == 169 && b[1] == 254) continue;   // no address assigned yet (network not authorized)
                options.Add(new HostAddressOption(unicast.Address.ToString(), unicast.PrefixLength, adapter.Name, NetworkMode.ZeroTier));
            }
        }
        return options.OrderBy(option => option.Address, StringComparer.Ordinal).ToList();
    }

    /// <summary>Why no address is available for <paramref name="mode"/>, for the error area.</summary>
    public static string NoAddressMessage(NetworkMode mode) => mode == NetworkMode.ZeroTier
        ? "This PC has no ZeroTier address. Install ZeroTier One, join the same network as your friends, make sure the network admin has authorized this PC, then try again. Or switch Network to LAN."
        : "This PC has no LAN connection. Connect it to your router (cable or Wi-Fi) and try again.";

    /// <summary>
    /// The host addresses from a join code that suit <paramref name="mode"/>: ZeroTier keeps only addresses on this PC's
    /// ZeroTier networks; LAN drops those and tries the same-LAN address first, then public/relay addresses.
    /// </summary>
    /// <summary>The name of the "can this PC reach the server" step (the VPS launcher has no host, only the server).</summary>
    internal static string PathStep => VpsEdition.Enabled ? "Anti Revival server" : "Path to host";

    public static List<string> AddressesForMode(IEnumerable<string> hosts, NetworkMode mode, string? preferredHost = null)
    {
        List<HostAddressOption> zeroTier = GetZeroTierOptions(), lan = GetAddressOptions();
        List<string> allHosts = HostAddressOverride.Prioritize(hosts, preferredHost);
        List<string> candidates = mode == NetworkMode.ZeroTier
            ? allHosts.Where(h => zeroTier.Any(o => o.Contains(h))).ToList()
            : allHosts.Where(h => !zeroTier.Any(o => o.Contains(h)))
                .OrderBy(h => lan.Any(o => o.Contains(h)) ? 0 : UpnpGateway.IsNonPublic(IPAddress.Parse(h)) ? 2 : 1).ToList();
        string? reachablePreference = preferredHost is not null && candidates.Contains(preferredHost, StringComparer.OrdinalIgnoreCase)
            ? preferredHost
            : null;
        return HostAddressOverride.Prioritize(candidates, reachablePreference);
    }

    public static string NoHostAddressMessage(NetworkMode mode, IEnumerable<string> hosts) => mode == NetworkMode.ZeroTier
        ? $"The code lists {string.Join(", ", hosts)}, but none of them is on your ZeroTier network ({string.Join(", ", GetZeroTierOptions().Select(o => o.RemoteSubnet))}). " +
          "The host must choose ZeroTier before Host & Play, and both PCs must be joined and authorized on the same ZeroTier network."
        : $"The code lists only ZeroTier addresses ({string.Join(", ", hosts)}). Switch Network to ZeroTier, or ask the host to host in LAN mode.";

    /// <summary>A short, read-only description of this PC's network for the page header (no router changes).</summary>
    public static (bool HasLan, string Status, string Detail) DescribeNetwork()
    {
        List<HostAddressOption> lan = GetAddressOptions();
        if (lan.Count == 0)
            return (false, "No network", "No LAN connection was found. Connect this PC to your router (cable or Wi-Fi), then refresh.");
        return (true, "LAN ready", "This PC: " + string.Join(", ", lan.Select(o => $"{o.Address} ({o.InterfaceName})")) +
                ". When you host, the launcher also asks your router (UPnP) for a public address and forwards only the FIFA 20 ports for that session.");
    }
    // ------------------------------------------------------------------ host

    public Task StartHostAsync(HostAddressOption address, CancellationToken cancellationToken = default) =>
        StartHostAsync(address, address.Address, [address.Address], cancellationToken);

    /// <param name="primary">The address used for QoS and as the default gameplay-relay address.</param>
    /// <param name="addresses">Every address guests may dial (LAN, router-forwarded public, relay); all go into the code and certificate.</param>
    public async Task StartHostAsync(HostAddressOption address, string primary, IReadOnlyList<string> addresses, CancellationToken cancellationToken = default)
    {
        if (HostState is HostState.Starting or HostState.Stopping)
            throw new InvalidOperationException("The host is already starting or stopping.");
        if (IsHostRunning)
            throw new InvalidOperationException("This PC is already hosting. Stop hosting first to change the address.");
        EnsureRuntime();
        StopOrphanHost();
        if (await IsTcpOpenAsync(address.Address, BridgePort))
            throw new InvalidOperationException($"TCP {BridgePort} on {address.Address} is already in use by another program. Close it (or another launcher that is hosting) and try again.");

        SetHost(HostState.Starting, $"Preparing the host on {address.Address}…", []);
        HostAddress = address.Address;
        HostAddresses = addresses.ToList();
        Log($"Host start requested: LAN {address.Address} ({address.InterfaceName}), addresses for guests {string.Join(", ", addresses)}.");
        ToolResult prepared = await RunToolAsync(["host-prepare", "--home", HostHome, "--address", primary, "--bind", address.Address, "--candidates", string.Join(",", addresses),
                "--relay-end", relayPortEndForSession.ToString(System.Globalization.CultureInfo.InvariantCulture)],
            null, TimeSpan.FromSeconds(60), cancellationToken);
        if (!prepared.Ok)
        {
            SetHost(HostState.Failed, "Host preparation failed: " + prepared.Error, []);
            throw new InvalidOperationException(HostStatusDetail);
        }
        HostCode = prepared.Json["code"]?.GetValue<string>() ?? "";
        HostAccountCode = prepared.Json["accountCode"]?.GetValue<string>() ?? "";

        File.WriteAllText(HostServerLogPath, $"[{DateTimeOffset.Now:O}] Starting FIFA 20 host backend on {address.Address}{Environment.NewLine}");
        var ready = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var failures = new List<string>();
        hostStopRequested = false;
        Process process = StartPython(["host-serve", "--home", HostHome], HostServerLogPath, line =>
        {
            if (line.Contains("LOCAL SERVICES READY", StringComparison.Ordinal)) ready.TrySetResult("ready");
            if (line.Contains("FAILED REQUIRED", StringComparison.Ordinal)) lock (failures) failures.Add(line.Trim());
        }, stdin: null);
        hostProcess = process;
        process.Exited += (_, _) => OnHostExited(process);
        File.WriteAllText(HostPidPath, JsonSerializer.Serialize(new { pid = process.Id, started = process.StartTime.ToUniversalTime().ToString("O") }));

        // The first start of 3.0.7+ also creates the AntiRevival 20 Server database and moves the clubs into it.
        Task finished = await Task.WhenAny(ready.Task, process.WaitForExitAsync(cancellationToken), Task.Delay(TimeSpan.FromSeconds(300), cancellationToken));
        if (finished != ready.Task)
        {
            string reason = process.HasExited
                ? $"The backend exited (code {process.ExitCode}). " + string.Join(" ", failures.Concat(TailLines(HostServerLogPath, 4)))
                : "The backend did not report ready within 300 seconds (the first start moves the clubs into the database; check host-server.log).";
            KillHostProcess();
            SetHost(HostState.Failed, reason, []);
            Log("Host start failed: " + reason);
            throw new InvalidOperationException(reason);
        }

        await VerifyHostAsync(cancellationToken);
    }

    public async Task VerifyHostAsync(CancellationToken cancellationToken = default)
    {
        if (!IsHostRunning)
        {
            SetHost(HostState.Stopped, "Not hosting.", []);
            return;
        }
        ToolResult verified = await RunToolAsync(["host-verify", "--home", HostHome, "--server-log", HostServerLogPath], null, TimeSpan.FromSeconds(60), cancellationToken);
        HostCode = verified.Json["code"]?.GetValue<string>() ?? HostCode;
        HostAccountCode = verified.Json["accountCode"]?.GetValue<string>() ?? HostAccountCode;
        IReadOnlyList<ServiceCheck> checks = verified.Checks;
        foreach (ServiceCheck check in checks) Log($"Host check {(check.Ok ? "OK  " : "FAIL")} {check.Name}: {check.Detail}");
        if (verified.Ok)
            SetHost(HostState.Running, $"Hosting on {HostAddress}. Every required service answered its own protocol check.", checks);
        else
        {
            string failed = string.Join(", ", checks.Where(c => c.Required && !c.Ok).Select(c => c.Name));
            SetHost(HostState.Degraded, $"The backend is running, but these required services failed their check: {(failed.Length == 0 ? verified.Error : failed)}.", checks);
        }
    }

    public async Task StopHostAsync()
    {
        if (!IsHostRunning)
        {
            SetHost(HostState.Stopped, "Not hosting.", []);
            return;
        }
        SetHost(HostState.Stopping, "Stopping the host backend…", HostChecks);
        hostStopRequested = true;
        KillHostProcess();
        for (int i = 0; i < 40 && await IsTcpOpenAsync(HostAddress, BridgePort); i++) await Task.Delay(250);
        // The AntiRevival 20 Server database runs detached from the backend (like FIFA 21's); stop it explicitly.
        ToolResult database = await RunToolAsync(["db", "stop", "--home", HostHome], null, TimeSpan.FromSeconds(90));
        Log(database.Ok ? "FIFA 20 club database stopped." : "FIFA 20 club database stop: " + database.Error);
        await StopNetworkAsync();
        SetHost(HostState.Stopped, "Hosting stopped. Guests can no longer sign in; this session's router mappings and relay agent are removed.", []);
        Log("Host stopped by the user.");
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private void OnHostExited(Process process)
    {
        try { HandleHostExit(process); }
        catch (Exception error) { Log("Host exit handling failed: " + error.Message); }   // never crash the launcher from a process callback
    }

    private void HandleHostExit(Process process)
    {
        if (!ReferenceEquals(process, hostProcess)) return;
        TryDelete(HostPidPath);
        if (hostStopRequested || HostState == HostState.Starting) return;
        string reason = $"The host backend stopped unexpectedly (exit {SafeExitCode(process)}). " + string.Join(" ", TailLines(HostServerLogPath, 3));
        Log(reason);
        SetHost(HostState.Failed, reason, []);
    }

    private void KillHostProcess()
    {
        Process? process = hostProcess;
        if (process is { HasExited: false })
        {
            try { process.Kill(entireProcessTree: true); process.WaitForExit(8000); }
            catch (Exception error) when (error is InvalidOperationException or Win32Exception) { }
        }
        TryDelete(HostPidPath);
    }

    /// <summary>Ends a backend left by a launcher that crashed before its job handle closed.</summary>
    private void StopOrphanHost()
    {
        try
        {
            if (!File.Exists(HostPidPath)) return;
            JsonObject? pid = JsonNode.Parse(File.ReadAllText(HostPidPath)) as JsonObject;
            int id = pid?["pid"]?.GetValue<int>() ?? 0;
            string started = pid?["started"]?.GetValue<string>() ?? "";
            using Process orphan = Process.GetProcessById(id);
            if (orphan.ProcessName.StartsWith("python", StringComparison.OrdinalIgnoreCase)
                && orphan.StartTime.ToUniversalTime().ToString("O") == started)
            {
                orphan.Kill(entireProcessTree: true);
                orphan.WaitForExit(8000);
                Log($"Stopped a host backend left running by a previous launcher session (PID {id}).");
            }
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or Win32Exception or IOException or JsonException) { }
        TryDelete(HostPidPath);
    }

    // ------------------------------------------------------------------ AntiRevival 20 Server database

    /// <summary>Where this PC's FIFA 20 host keeps its clubs (helper "db status"): backend, running, port.</summary>
    public async Task<JsonObject> GetDatabaseStatusAsync()
    {
        if (!File.Exists(Path.Combine(HostHome, "host-settings.json")))
            return new JsonObject { ["ok"] = true, ["backend"] = "not hosted yet" };
        return (await RunToolAsync(["db", "status", "--home", HostHome], null, TimeSpan.FromSeconds(60))).Json;
    }

    /// <summary>"migrate" (files -> PostgreSQL, backups first) or "rollback" (PostgreSQL -> files, nothing played is lost).</summary>
    public async Task<string> RunDatabaseActionAsync(string action)
    {
        if (IsHostRunning) throw new InvalidOperationException("Stop hosting FIFA 20 first: the host is using its clubs.");
        if (!File.Exists(Path.Combine(HostHome, "host-settings.json")))
            throw new InvalidOperationException("Host FIFA 20 once first.");
        ToolResult result = await RunToolAsync(["db", action, "--home", HostHome], null, TimeSpan.FromMinutes(15));
        if (!result.Ok) throw new InvalidOperationException(result.Error);
        string done = action == "rollback"
            ? $"Clubs are back in files; the previous files are kept in {result.Json["previousSqlite"]?.GetValue<string>()}."
            : "Clubs are in the AntiRevival 20 Server database (backups of the files were made first).";
        Log("FIFA 20 database " + action + ": " + done);
        return done;
    }

    // ------------------------------------------------------------------ guest passes

    public async Task<(string Code, string DisplayName)> CreateGuestPassAsync(string playerName)
    {
        if (!File.Exists(Path.Combine(HostHome, "host-settings.json")))
            throw new InvalidOperationException("Start hosting once before creating guest passes.");
        ToolResult result = await RunToolAsync(["pass-create", "--home", HostHome, "--name", playerName], null, TimeSpan.FromSeconds(60));
        if (!result.Ok) throw new InvalidOperationException(result.Error);
        string name = result.Json["displayName"]?.GetValue<string>() ?? playerName;
        Log($"Guest pass created for '{name}' ({result.Json["username"]?.GetValue<string>()}).");
        return (result.Json["code"]?.GetValue<string>() ?? "", name);
    }

    public async Task<IReadOnlyList<GuestPass>> ListGuestPassesAsync()
    {
        if (!File.Exists(Path.Combine(HostHome, "host-settings.json"))) return [];
        ToolResult result = await RunToolAsync(["pass-list", "--home", HostHome], null, TimeSpan.FromSeconds(30));
        return (result.Json["passes"] as JsonArray ?? []).OfType<JsonObject>().Select(item => new GuestPass(
            item["username"]?.GetValue<string>() ?? "", item["displayName"]?.GetValue<string>() ?? "",
            item["clubName"]?.GetValue<string>() ?? "", item["enabled"]?.GetValue<bool>() ?? false,
            item["createdAt"]?.GetValue<long>() ?? 0)).ToList();
    }

    public async Task RevokeGuestPassAsync(string username)
    {
        ToolResult result = await RunToolAsync(["pass-revoke", "--home", HostHome, "--username", username], null, TimeSpan.FromSeconds(30));
        if (!result.Ok) throw new InvalidOperationException(result.Error);
        Log($"Guest pass {username} revoked; its sessions were ended.");
    }

    // ------------------------------------------------------------------ firewall

    /// <summary>Firewall scope: always Any (owner: accept any connection, like FIFA 21's internet sessions). LocalSubnet
    /// refused ZeroTier/VPN guests, whose addresses are not on the host's Ethernet subnet. Only these three ports open.</summary>
    public static string FirewallScope(bool internet) => "Any";

    /// <summary>Reads the launcher's own inbound rules (no elevation needed).</summary>
    public async Task<(bool Present, string Detail)> GetFirewallStatusAsync(bool internet)
    {
        string scope = FirewallScope(internet);
        string script = $"$r = Get-NetFirewallRule -Group '{FirewallGroup}' -ErrorAction SilentlyContinue; " +
                        "if (-not $r) { 'NONE' } else { $r | ForEach-Object { $_.DisplayName + '|' + $_.Enabled + '|' + $_.Description } }";
        (int code, string output) = await RunPowerShellAsync(script, TimeSpan.FromSeconds(30));
        if (code != 0) return (false, "Could not read Windows Firewall rules: " + output.Trim());
        string[] lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length == 0 || lines[0] == "NONE") return (false, "No Anti Revival inbound rules exist yet.");
        // "Any" rules also cover LAN guests; LocalSubnet rules do not cover internet guests.
        bool ok = lines.Length >= 3 && lines.All(line => line.Contains("|True|", StringComparison.Ordinal) && line.Contains("v2", StringComparison.Ordinal))
                  && lines.All(line => line.Contains("scope=Any", StringComparison.Ordinal));   // older LocalSubnet rules are replaced
        return ok
            ? (true, $"Inbound TCP {BridgePort}, UDP {QosUdpPort} and UDP {RelayPortStart}-{RelayPortEnd} allowed ({(lines[0].Contains("scope=Any") ? "from any address" : "from your local network only")}).")
            : (false, $"The Anti Revival rules are missing, disabled or too narrow for this session ({scope} needed).");
    }

    public string DescribeFirewallChange(bool internet) =>
        $"Windows will ask for administrator approval to add three inbound rules (group \"{FirewallGroup}\"):\n\n" +
        $"  • TCP {BridgePort}  – Host bridge (TLS, certificate-pinned)\n" +
        $"  • UDP {QosUdpPort}  – QoS latency probes\n" +
        $"  • UDP {RelayPortStart}-{RelayPortEnd} – gameplay relay\n\n" +
        "They accept guests from any address (LAN, ZeroTier, VPN or the internet), like FIFA 21. " +
        "Nothing else is opened, and \"Remove rules\" deletes them.";

    public async Task<string> ApplyFirewallAsync(bool internet)
    {
        string scope = FirewallScope(internet);
        string description = $"Anti Revival FIFA 20 host v2 scope={scope}";
        string script =
            $"$ErrorActionPreference='Stop'; Remove-NetFirewallRule -Group '{FirewallGroup}' -ErrorAction SilentlyContinue; " +
            $"$common = @{{ Direction='Inbound'; Action='Allow'; Profile='Any'; Group='{FirewallGroup}'; RemoteAddress='{scope}'; Description='{description}' }}; " +
            $"New-NetFirewallRule @common -DisplayName 'Anti Revival FIFA 20 Host bridge (TCP {BridgePort})' -Protocol TCP -LocalPort {BridgePort} | Out-Null; " +
            $"New-NetFirewallRule @common -DisplayName 'Anti Revival FIFA 20 Host QoS (UDP {QosUdpPort})' -Protocol UDP -LocalPort {QosUdpPort} | Out-Null; " +
            $"New-NetFirewallRule @common -DisplayName 'Anti Revival FIFA 20 Host relay (UDP {RelayPortStart}-{RelayPortEnd})' -Protocol UDP -LocalPort '{RelayPortStart}-{RelayPortEnd}' | Out-Null";
        int code = await RunElevatedPowerShellAsync(script);
        Log(code == 0 ? $"Firewall rules applied (scope {scope})." : $"Firewall change failed (exit {code}).");
        return code == 0 ? "Firewall rules applied." : code == 1223 ? "Windows administrator approval was declined." : $"Windows did not apply the firewall rules (exit {code}).";
    }

    public async Task<string> RemoveFirewallAsync()
    {
        int code = await RunElevatedPowerShellAsync($"Remove-NetFirewallRule -Group '{FirewallGroup}' -ErrorAction SilentlyContinue; exit 0");
        Log(code == 0 ? "Anti Revival firewall rules removed." : $"Firewall rule removal failed (exit {code}).");
        return code == 0 ? "Anti Revival firewall rules removed." : $"Windows did not remove the rules (exit {code}).";
    }

    // ------------------------------------------------------------------ guest

    /// <summary>Which launch mode owns the Online Client process (exactly one at a time).</summary>
    public OnlineRole ClientRole { get; private set; } = OnlineRole.None;
    public bool IsGuestSessionActive => ClientRole == OnlineRole.Guest && IsGuestRunning;
    /// <summary>The host's own player client (Host mode only): its state never touches the Guest card.</summary>
    public string HostPlayerStatus { get; private set; } = "";

    private string ClientHome(OnlineRole role) => role == OnlineRole.Host ? Path.Combine(HostHome, "player") : GuestHome;
    private string ClientLogPath(OnlineRole role) => role == OnlineRole.Host ? Path.Combine(LogsRoot, "host-player-client.log") : GuestBridgeLogPath;
    public string ClientEventsPath => Path.Combine(ClientHome(ClientRole == OnlineRole.None ? OnlineRole.Guest : ClientRole), "bridge", "game-events.jsonl");

    private void SetClient(OnlineRole role, GuestState state, string detail, IReadOnlyList<ServiceCheck> checks)
    {
        if (role == OnlineRole.Guest) SetGuest(state, detail, checks);
        else { HostPlayerStatus = detail; StateChanged?.Invoke(); }
    }

    private static string RoleLabel(OnlineRole role) => role == OnlineRole.Host ? "Host player client" : "Guest";

    /// <summary>guest-probe for one host address; the VPS edition probes its FIFA 20 QoS port (FIFA 21 has 17502 there).</summary>
    private static string[] ProbeArguments(string host, JoinTarget target) => VpsEdition.Enabled
        ? ["guest-probe", "--host", host, "--port", target.Port.ToString(), "--pin", target.Pin, "--qos-port", VpsEdition.Fifa20QosPort.ToString()]
        : ["guest-probe", "--host", host, "--port", target.Port.ToString(), "--pin", target.Pin];

    public Task<ToolResult> CheckHostAsync(JoinTarget target, CancellationToken cancellationToken = default) =>
        CheckHostAsync(target, OnlineRole.Guest, cancellationToken);

    private async Task<ToolResult> CheckHostAsync(JoinTarget target, OnlineRole role, CancellationToken cancellationToken)
    {
        EnsureRuntime();
        bool live = IsGuestRunning && ClientRole == role;
        SetClient(role, live ? GuestState : GuestState.Checking, $"Checking {target.Host}…", []);
        Log($"{RoleLabel(role)} check of {target.Host}:{target.Port} ({(target.HasPin ? "pinned" : "no pin")}).");
        ToolResult result = await RunToolAsync(
            [.. ProbeArguments(target.Host, target)], null, TimeSpan.FromSeconds(45), cancellationToken);
        foreach (ServiceCheck check in result.Checks) Log($"{RoleLabel(role)} check {(check.Ok ? "OK  " : "FAIL")} {check.Name}: {check.Detail}");
        if (live) return result;      // keep showing the live connection
        if (!result.Ok)
            SetClient(role, GuestState.Failed, $"{target.Host} did not pass the host checks. See the failed rows below.", result.Checks);
        else if (!target.HasPin)
            SetClient(role, GuestState.Reachable,
                $"A host backend answers on {target.Host}, but without the join code its identity is unverified " +
                $"(certificate fingerprint {result.Json["observedPin"]?.GetValue<string>()}). Paste your join code to sign in.", result.Checks);
        else
            SetClient(role, GuestState.Reachable, $"Host {target.Host} is verified and its services answer. Join to sign in.", result.Checks);
        return result;
    }

    public Task JoinHostAsync(JoinTarget target, CancellationToken cancellationToken = default) => JoinHostAsync(target, OnlineRole.Guest, cancellationToken);

    private async Task JoinHostAsync(JoinTarget target, OnlineRole role, CancellationToken cancellationToken = default)
    {
        if (IsGuestRunning)
            throw new InvalidOperationException(ClientRole == role
                ? "Already connected. Leave first."
                : $"The {ClientRole} session is still running. Stop it before starting {role} mode.");
        if (!target.HasPin || !target.HasPass)
            throw new InvalidOperationException("Joining needs the full join code from the Host (AR20:…:<pass>:<secret>). An IP address alone can only be checked.");
        EnsureRuntime();
        samePcHostBridge = role == OnlineRole.Guest ? SamePcHostBridge(target) : null;
        var busy = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
            .Where(endpoint => IPAddress.IsLoopback(endpoint.Address) || endpoint.Address.Equals(IPAddress.Any))
            .Select(endpoint => endpoint.Port).ToHashSet();
        string[] conflicts = GuestBridgePorts.Where(port => busy.Contains(port.Port)).Select(port => $"{port.Name} TCP {port.Port}").ToArray();
        if (samePcHostBridge is not null)
            Log($"Same PC: the host player on this PC already serves FIFA 20's local ports; this launcher joins as its own player " +
                "through them (its game is routed by process, as FIFA 21 does).");
        else if (conflicts.Length > 0)
            throw new InvalidOperationException("These local ports used by the FIFA 20 Online Client are already in use: " + string.Join(", ", conflicts) +
                                                ". Stop FIFA 21 Local services or other FIFA launchers, then try again.");

        ToolResult probe = await CheckHostAsync(target, role, cancellationToken);
        if (!probe.Ok) throw new InvalidOperationException(role == OnlineRole.Guest ? GuestStatusDetail : HostPlayerStatus);

        SetClient(role, GuestState.Connecting, $"Signing in to {target.Host}…", probe.Checks);
        string home = ClientHome(role), runtime = Path.Combine(home, "bridge"), logPath = ClientLogPath(role);
        Directory.CreateDirectory(runtime);
        foreach (string stale in new[] { "join-result.json", "bridge-ready.json", "bridge-error.log" })
            try { File.Delete(Path.Combine(runtime, stale)); } catch (IOException) { }
        string roleArg = role == OnlineRole.Host ? "host" : "guest";
        File.WriteAllText(logPath, $"[{DateTimeOffset.Now:O}] {RoleLabel(role)} signing in to {target.Host}:{target.Port}{Environment.NewLine}");
        guestStopRequested = false;
        if (target.IsAccountCode && AccountProfiles.Problem(target.Account ?? "") is { } accountProblem)
            throw new InvalidOperationException(accountProblem);
        string credentials = JsonSerializer.Serialize(new { username = target.Username, password = target.Password, account = target.Account ?? "", friends = Friends });
        Process process = StartPython(["client-join", "--role", roleArg, "--home", home, "--host", target.Host, "--port", target.Port.ToString(), "--pin", target.Pin,
                "--clubs", ClubsFolder, .. (samePcHostBridge is null ? Array.Empty<string>() : ["--same-pc", samePcHostBridge])],
            logPath, null, stdin: credentials);
        guestProcess = process;
        ClientRole = role;
        process.Exited += (_, _) => OnGuestExited(process);

        // Sign-in, then the main club (portable clubs): its upload/download can take a while, and a conflict waits for the player.
        DateTime deadline = DateTime.UtcNow.AddSeconds(120);
        string ready = Path.Combine(runtime, "bridge-ready.json"), joined = Path.Combine(runtime, "join-result.json"), error = Path.Combine(runtime, "bridge-error.log");
        string conflictPath = Path.Combine(runtime, "club-conflict.json");
        while (DateTime.UtcNow < deadline && !File.Exists(ready) && !process.HasExited)
        {
            if (File.Exists(conflictPath) && !File.Exists(Path.Combine(runtime, "club-choice.json")))
            {
                await ResolveClubConflictAsync(conflictPath, Path.Combine(runtime, "club-choice.json"), target.Host, role);
                deadline = DateTime.UtcNow.AddSeconds(120);
            }
            await Task.Delay(250, cancellationToken);
        }

        JsonObject? join = File.Exists(joined) ? JsonNode.Parse(File.ReadAllText(joined)) as JsonObject : null;
        if (!File.Exists(ready))
        {
            string reason = join?["ok"]?.GetValue<bool>() == false
                ? "The host refused the sign-in: " + (join["error"]?.GetValue<string>() ?? "unknown error")
                : File.Exists(error) ? "The Online Client stopped: " + File.ReadAllText(error).Trim()
                : process.HasExited ? $"The Online Client exited (code {SafeExitCode(process)}). " + string.Join(" ", TailLines(logPath, 3))
                : "The Online Client did not become ready within 120 seconds.";
            guestStopRequested = true;
            KillGuestProcess();
            ClientRole = OnlineRole.None;
            SetClient(role, GuestState.Failed, reason, probe.Checks);
            Log($"{RoleLabel(role)} sign-in failed: " + reason);
            throw new InvalidOperationException(reason);
        }

        string club = join?["clubName"]?.GetValue<string>() ?? "";
        if (join?["club"]?["message"]?.GetValue<string>() is { Length: > 0 } clubMessage)
            Log($"{RoleLabel(role)} main club ({join["club"]?["action"]?.GetValue<string>()}): {clubMessage}");
        SignedInName = join?["displayName"]?.GetValue<string>() ?? "";
        GuestIdentity = (SignedInName.Length > 0 ? SignedInName : "Player") + (club.Length > 0 ? " · " + club : "");
        await VerifyClientAsync(role, probe.Checks, cancellationToken);
    }

    public Task VerifyGuestAsync(IReadOnlyList<ServiceCheck>? hostChecks = null, CancellationToken cancellationToken = default) =>
        VerifyClientAsync(OnlineRole.Guest, hostChecks, cancellationToken);

    private async Task VerifyClientAsync(OnlineRole role, IReadOnlyList<ServiceCheck>? hostChecks, CancellationToken cancellationToken)
    {
        if (!IsGuestRunning || ClientRole != role)
        {
            if (role == OnlineRole.Guest) SetGuest(GuestState.Disconnected, "Not connected.", []);
            return;
        }
        ToolResult verified = await RunToolAsync(["client-verify", "--role", role == OnlineRole.Host ? "host" : "guest",
            .. (role == OnlineRole.Guest && samePcHostBridge is not null ? new[] { "--home", ClientHome(role), "--same-pc", samePcHostBridge } : [])],
            null, TimeSpan.FromSeconds(60), cancellationToken);
        var checks = (hostChecks ?? GuestChecks.Where(c => c.Name is "Host bridge" or "QoS UDP" or "Gameplay relay").ToList()).Concat(verified.Checks).ToList();
        foreach (ServiceCheck check in verified.Checks) Log($"{RoleLabel(role)} check {(check.Ok ? "OK  " : "FAIL")} {check.Name}: {check.Detail}");
        ClientConnected = verified.Ok;
        if (verified.Ok)
            SetClient(role, GuestState.Connected, $"Signed in as {GuestIdentity}. The FUT session, club and Blaze connection are live on the host.", checks);
        else
            SetClient(role, GuestState.Failed, "Signed in, but the session checks through the Online Client failed. See the failed rows below.", checks);
    }

    /// <summary>True after the running client passed its session checks (either role).</summary>
    public bool ClientConnected { get; private set; }

    public async Task LeaveHostAsync()
    {
        OnlineRole role = ClientRole;
        guestStopRequested = true;
        if (IsGuestRunning && File.Exists(Path.Combine(ClientHome(role == OnlineRole.None ? OnlineRole.Guest : role), "bridge", "club-session.json")))
        {
            // The last save of the main club to this PC before the Online Client stops (it also saves every minute).
            ToolResult saved = await RunToolAsync(["club-save", "--home", ClientHome(role == OnlineRole.None ? OnlineRole.Guest : role)], null, TimeSpan.FromSeconds(60));
            Log(saved.Ok ? $"Main club saved to this PC ({saved.Json["detail"]?.GetValue<string>()})." : "Main club final save: " + saved.Error);
        }
        KillGuestProcess();
        UnregisterSamePcGames();
        GuestIdentity = "";
        ClientConnected = false;
        ClientRole = OnlineRole.None;
        if (role == OnlineRole.Guest) SetGuest(GuestState.Disconnected, "Left the host. The Online Client is stopped.", []);
        else SetClient(OnlineRole.Host, GuestState.Disconnected, "", []);
        if (role != OnlineRole.None) Log($"{RoleLabel(role)} stopped.");
    }

    // ------------------------------------------------------------------ Overview and friends (3.0.7)

    private string OverviewCachePath => Path.Combine(dataRoot, "overview-cache.json");

    /// <summary>True while this PC is signed in to a FIFA 20 host (either role): the host answers Overview and friends.</summary>
    public bool CanFetchOverview => IsGuestRunning && ClientRole != OnlineRole.None;

    /// <summary>The FIFA 20 host's Overview (helper "overview"), saved as the local copy {fetchedAt, source, data}.</summary>
    public async Task<JsonObject> FetchOverviewAsync()
    {
        if (!CanFetchOverview) throw new InvalidOperationException("Host or join a FIFA 20 session to read the latest match history from the host.");
        ToolResult result = await RunToolAsync(["overview", "--home", ClientHome(ClientRole)], null, TimeSpan.FromSeconds(40));
        if (!result.Ok) throw new InvalidOperationException(result.Error);
        var saved = new JsonObject
        {
            ["fetchedAt"] = DateTimeOffset.Now.ToString("O"),
            ["source"] = ClientRole == OnlineRole.Host ? "this PC (you are hosting)" : $"host {result.Json["host"]?.GetValue<string>()}",
            ["data"] = result.Json["data"]?.DeepClone(),
        };
        Directory.CreateDirectory(dataRoot);
        string temporary = OverviewCachePath + ".tmp";
        File.WriteAllText(temporary, saved.ToJsonString());
        File.Move(temporary, OverviewCachePath, overwrite: true);
        return saved;
    }

    public JsonObject? LoadOverviewCache()
    {
        try { return File.Exists(OverviewCachePath) ? JsonNode.Parse(File.ReadAllText(OverviewCachePath)) as JsonObject : null; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    /// <summary>
    /// Friends on the host this PC is signed in to (helper "friends"): sends the friends list and/or the friend to play
    /// (empty = anyone) and returns {playWith, friends:[{name, online, inMatch, mutual, playingWithYou}]}.
    /// </summary>
    public async Task<JsonObject> FriendsAsync(bool sendList = false, string? playWith = null)
    {
        if (!CanFetchOverview) throw new InvalidOperationException("Join or host FIFA 20 first: friends are looked up on the host you play on.");
        var arguments = new List<string> { "friends", "--home", ClientHome(ClientRole) };
        if (sendList) { arguments.Add("--friends"); arguments.Add(string.Join(",", Friends)); }
        if (playWith is not null) { arguments.Add("--play-with"); arguments.Add(playWith); }
        ToolResult result = await RunToolAsync(arguments, null, TimeSpan.FromSeconds(30));
        if (!result.Ok) throw new InvalidOperationException(result.Error);
        if (playWith is not null) Log(playWith.Length > 0 ? $"Play a friend: online Friendlies now pair you only with {playWith} (10 minutes)." : "Play a friend: cleared; Friendlies pair anyone.");
        return result.Json;
    }

    // ------------------------------------------------------------------ portable clubs (3.0.7, FIFA 21's design)

    /// <summary>Main clubs saved on this PC (FIFA20Online\clubs\&lt;account&gt;.club.json), carried to every host.</summary>
    public string ClubsFolder => Path.Combine(dataRoot, "clubs");

    /// <summary>Asks the player which copy stays their main club when both changed (set by the main window).</summary>
    public Func<ClubConflict, Task<ClubChoice>>? ClubConflictResolver { get; set; }

    private async Task ResolveClubConflictAsync(string conflictPath, string choicePath, string host, OnlineRole role)
    {
        string choice = "cancel";
        try
        {
            if (JsonNode.Parse(File.ReadAllText(conflictPath)) is JsonObject c && ClubConflictResolver is not null)
            {
                string account = c["account"]?.GetValue<string>() ?? "";
                var conflict = new ClubConflict(account, role == OnlineRole.Host ? "this PC's host" : $"host {host}",
                    c["host"] as JsonObject ?? new JsonObject(), c["mine"] as JsonObject ?? new JsonObject(), c["message"]?.GetValue<string>() ?? "",
                    DateTimeOffset.TryParse(c["mineSavedAt"]?.GetValue<string>(), out var saved) ? saved : null);
                Log($"Two different copies of '{account}' were found: waiting for the player to choose the main club.");
                choice = await ClubConflictResolver(conflict) switch
                {
                    ClubChoice.Mine => "mine", ClubChoice.Host => "host", _ => "cancel",
                };
            }
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException) { Log("Club choice: " + error.Message); }
        File.WriteAllText(choicePath, new JsonObject { ["choice"] = choice }.ToJsonString());
        Log($"Main club choice: {choice}.");
    }

    private void OnGuestExited(Process process)
    {
        try { HandleGuestExit(process); }
        catch (Exception error) { Log("Client exit handling failed: " + error.Message); }
    }

    private void HandleGuestExit(Process process)
    {
        if (!ReferenceEquals(process, guestProcess) || guestStopRequested) return;
        OnlineRole role = ClientRole;
        ClientConnected = false;
        string reason = $"The Online Client ended (exit {SafeExitCode(process)}). " + string.Join(" ", TailLines(ClientLogPath(role), 2));
        Log($"{RoleLabel(role)}: {reason}");
        ClientRole = OnlineRole.None;
        SetClient(role, GuestState.Failed, reason, []);
    }

    private void KillGuestProcess()
    {
        Process? process = guestProcess;
        if (process is { HasExited: false })
        {
            try { process.Kill(entireProcessTree: true); process.WaitForExit(5000); }
            catch (Exception error) when (error is InvalidOperationException or Win32Exception) { }
        }
    }
    // ------------------------------------------------------------------ FIFA 20 (offline)

    /// <summary>Starts FIFA20.exe exactly as installed: no hosts routing, no bridge, no patch.</summary>
    public int LaunchGameOffline()
    {
        string path = GamePath;
        if (!File.Exists(path))
            throw new InvalidOperationException("FIFA20.exe was not found. Choose it with Browse first.");
        if (Process.GetProcessesByName("FIFA20").Length > 0)
            throw new InvalidOperationException("FIFA 20 is already running.");
        using Process? game = Process.Start(new ProcessStartInfo(path) { WorkingDirectory = Path.GetDirectoryName(path)!, UseShellExecute = true });
        Log($"FIFA 20 started normally (offline, PID {game?.Id}) from {path}. No online routing or patch was applied.");
        return game?.Id ?? 0;
    }

    // ------------------------------------------------------------------ automatic Host / Guest play

    /// <summary>One line per stage of the automatic workflow, shown above the checks.</summary>
    public IReadOnlyList<ServiceCheck> PlaySteps { get; private set; } = [];
    public string PlayRole { get; private set; } = "";
    public bool HostsRoutingActive => HostsRouting.Fifa20.HasOurLines();

    private readonly List<ServiceCheck> steps = [];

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
    public static string ForwardPorts => $"TCP {BridgePort}, UDP {QosUdpPort} and UDP {RelayPortStart}-{RelayPortEnd}";

    private void Step(string name, bool? ok, string detail)
    {
        int index = steps.FindIndex(s => s.Name == name);
        // A step that is still running is shown as not required + not ok ("…").
        var row = new ServiceCheck(name, ok is not null, ok == true, ok is null ? "… " + detail : detail);
        if (index >= 0) steps[index] = row; else steps.Add(row);
        PlaySteps = steps.ToList();
        Log($"[{PlayRole}] {name}: {(ok is null ? "working" : ok.Value ? "OK" : "FAILED")} — {detail}");
        StateChanged?.Invoke();
    }

    private void StartSteps(string role)
    {
        PlayRole = role;
        steps.Clear();
        PlaySteps = [];
        StateChanged?.Invoke();
    }

    /// <summary>
    /// Host: start + verify the backend, (consented) firewall, the host's own player pass, the
    /// host's own Online Client session, hosts routing, then FIFA 20 with observation.
    /// </summary>
    public async Task HostAndPlayAsync(HostAddressOption address, string playerName, Func<string, bool> confirmFirewall)
    {
        if (IsGuestSessionActive) throw new InvalidOperationException("A Guest session is running. Press Stop & restore before hosting.");
        if (Interlocked.Exchange(ref playInProgress, 1) == 1) throw new InvalidOperationException("A Play action is already running.");
        try { await HostAndPlayCoreAsync(address, playerName, confirmFirewall); }
        finally { Interlocked.Exchange(ref playInProgress, 0); }
    }

    private int playInProgress;

    private async Task HostAndPlayCoreAsync(HostAddressOption lan, string playerName, Func<string, bool> confirmFirewall)
    {
        StartSteps("Host");
        if (!File.Exists(GamePath)) Fail("FIFA 20", "FIFA20.exe was not found. Choose it under Game launch first.");
        bool startedHere = false;
        gameLaunched = false;
        try
        {
            if (!IsHostRunning)
            {
                startedHere = true;
                (string primary, List<string> addresses, bool internet) = await PrepareHostNetworkAsync(lan);
                Step("Host services", null, $"starting the backend for {string.Join(", ", addresses)}");
                try { await StartHostAsync(lan, primary, addresses); }
                catch (Exception error) { Fail("Host services", error.Message); }
                SessionInternet = internet;
            }
            if (HostState != HostState.Running) Fail("Host services", HostStatusDetail);
            Step("Host services", true, "all required services answered their protocol checks");

            (bool firewallReady, string firewallDetail) = await GetFirewallStatusAsync(SessionInternet);
            if (!firewallReady)
            {
                if (confirmFirewall(DescribeFirewallChange(SessionInternet)))
                {
                    string applied = await ApplyFirewallAsync(SessionInternet);
                    (firewallReady, firewallDetail) = await GetFirewallStatusAsync(SessionInternet);
                    Step("Firewall", firewallReady, firewallReady ? firewallDetail : applied + " Guests on other PCs will be blocked.");
                }
                else Step("Firewall", false, "Not changed (declined). This PC can play on its own host, but guests on other PCs will be blocked.");
            }
            else Step("Firewall", true, firewallDetail);

            // The host plays as the selected account through the same account code friends join with: the host's server
            // serves one account per name, so the account (and its club) is the same every session, never a numbered copy.
            JoinTarget own;
            try { own = JoinTarget.Parse(HostAccountCode) with { Account = playerName }; }
            catch (FormatException) { Fail("Account", "The host did not report its account code; stop hosting and press Host & Play again."); throw; }
            if (!own.IsAccountCode) Fail("Account", "The host did not report its account code; stop hosting and press Host & Play again.");

            Step("Invite", true, "Give your friends the code shown below. It lists " + string.Join(", ", HostAddresses) +
                                 "; each friend picks their own account in Join & Play and their launcher picks the address that works.");
            // The host's own game always talks to this PC on its LAN address.
            await ConnectAndPlayAsync(own.WithHost(lan.Address), OnlineRole.Host);
        }
        catch when (startedHere && !gameLaunched)
        {
            // Failed before FIFA 20 started: undo everything this attempt created
            // (host player client, host services, router mappings, relay agent).
            Log("Host & Play failed before the game started; rolling back this attempt.");
            if (IsGuestRunning && ClientRole == OnlineRole.Host) await LeaveHostAsync();
            if (IsHostRunning) await StopHostAsync();
            await StopNetworkAsync();
            throw;
        }
    }

    /// <summary>True when this host session can be reached from the internet (router-forwarded or relay).</summary>
    public bool SessionInternet { get; private set; }
    private bool gameLaunched;

    private Process? relayAgent;
    private UpnpGateway? gateway;
    private readonly List<UpnpGateway.Mapping> createdMappings = [];

    /// <summary>
    /// LAN address, then the router: UPnP public address + only this session's port mappings (tracked and
    /// removed on Stop), CGNAT detection, then the optional relay. Returns the primary address and every
    /// address guests may dial, LAN first.
    /// </summary>
    private async Task<(string Primary, List<string> Addresses, bool Internet)> PrepareHostNetworkAsync(HostAddressOption lan)
    {
        relayPortEndForSession = RelayPortEnd;
        string? routerAddress = null, relayUsed = null;
        var addresses = new List<string> { lan.Address };
        string primary = lan.Address;
        bool internet = false;
        if (lan.Mode == NetworkMode.ZeroTier)
        {
            // ZeroTier is the primary private path. If configured, the public relay is also advertised so
            // guests outside that ZeroTier network can join through the relay.
            Step("Network", true, $"ZeroTier address {lan.Address} ({lan.InterfaceName}); ZeroTier guests can join directly. Router mappings are not used.");
            if (await NetworkPath.KeepZeroTierOutsideTunnelAsync() is { } path) Step("ZeroTier path", path.Ok, path.Detail);
        }
        else
        {
            await CleanupLeftoverMappingsAsync(lan.Address);
            Step("Network", true, $"LAN address {lan.Address} ({lan.InterfaceName})");

            (bool mapped, IPAddress? publicIp) = await MapRouterAsync(lan);
            if (mapped && publicIp is not null)
            {
                addresses.Add(publicIp.ToString());
                primary = publicIp.ToString();
                internet = true;
                routerAddress = publicIp.ToString();
            }
        }

        (string relayAddress, string relayToken) = LoadRelaySettings();
        if (relayAddress.Length == 0)
            Step("Relay", internet || lan.Mode == NetworkMode.ZeroTier,
                internet ? "not needed (a direct internet path is available)"
                    : lan.Mode == NetworkMode.ZeroTier
                        ? "not configured. ZeroTier guests can join directly; guests outside that network need a relay."
                        : "not configured. Only LAN guests can join this session. Add a relay under Host → Relay to reach guests behind other routers.");
        else
        {
            Step("Relay", null, $"connecting to relay {relayAddress}");
            string? relayIp = await StartRelayAgentAsync(relayAddress, relayToken, lan.Address);
            if (relayIp is null) Step("Relay", false, $"Could not use relay {relayAddress}: {RelayStatus}" +
                (lan.Mode == NetworkMode.ZeroTier ? " ZeroTier guests can still join directly." : ""));
            else
            {
                Fifa20HostNetworkPlan plan = Fifa20HostNetworkPlan.AddRelay(primary, addresses, internet, relayIp);
                primary = plan.Primary;
                addresses = plan.Addresses.ToList();
                internet = plan.Internet;
                Step("Relay", true, $"connected to {relayAddress} ({relayIp}); guests that cannot reach this PC directly use it");
                relayUsed = relayIp;
            }
        }
        // As FIFA 21: say plainly who can join this session and through which address.
        if (lan.Mode != NetworkMode.ZeroTier)
        {
            if (routerAddress is not null)
                Step("Internet guests", true, $"guests on other networks join through {routerAddress}; guests on your network use {lan.Address}" +
                    (relayUsed is null ? "" : $"; guests that cannot reach this PC use the relay {relayUsed}") +
                    $". The gameplay relay supports {Fifa21RelayPortPlan.MatchCapacity(RelayPortStart, relayPortEndForSession)} simultaneous match(es). Every address is in the code.");
            else if (relayUsed is not null)
                Step("Internet guests", true, $"guests on other networks join through the relay {relayUsed}; guests on your network use {lan.Address}. Both addresses are in the code.");
            else
                Warn("Internet guests", $"Only guests on your own network ({lan.RemoteSubnet}) can join this session; hosting itself is fine. " +
                                        $"Internet guests cannot, because the Router step could not forward the required ports. {RouterFallbackReason}");
        }
        return (primary, addresses.Distinct().ToList(), internet);
    }

    /// <summary>Last gameplay relay port the router forwarded this session (the server only allocates up to it).</summary>
    private int relayPortEndForSession = RelayPortEnd;

    /// <summary>
    /// FIFA 21's router step (Fifa21OnlineManager.MapRouterAsync): diagnose the router against what the internet sees (STUN),
    /// so a router that hides its WAN address still hosts; map and verify every required port; then map the gameplay relay
    /// pair by pair and keep what the router accepts (routers that cap mappings host fewer simultaneous matches instead of
    /// none). Before 3.0.11 FIFA 20 dropped internet hosting when the router refused any one of 22 mappings.
    /// </summary>
    private async Task<(bool Mapped, IPAddress? PublicIp)> MapRouterAsync(HostAddressOption lan)
    {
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
            Step("Router (UPnP)", false, nat.Message + "\nGuests on your own network or ZeroTier can still join, and internet guests can also use a relay.");
            return (false, null);
        }
        UpnpGateway router = gateway;
        Step("Router (UPnP)", null, $"forwarding TCP {BridgePort}, UDP {QosUdpPort} and the gameplay relay ports to {router.LocalAddress} for this session");

        async Task<string?> EnsureMappingAsync(UpnpGateway.Mapping mapping, List<UpnpGateway.Mapping>? newlyCreated = null)
        {
            string? owner = await router.ExistingMappingClientAsync(mapping);
            if (owner is { Length: > 0 } && owner != router.LocalAddress.ToString() && await router.RemoveStaleMappingAsync(mapping, owner, BridgePort))
            {
                Log($"Removed a stale Anti Revival router mapping {mapping.Protocol} {mapping.Port} that pointed at {owner} (no host answers there).");
                owner = null;
            }
            if (owner is { Length: > 0 } && owner != router.LocalAddress.ToString())
                return $"{mapping.Protocol} {mapping.Port} is already forwarded to {owner} on the router; Anti Revival left that mapping alone.";
            if (owner != router.LocalAddress.ToString())
            {
                try
                {
                    await router.AddMappingAsync(mapping, "Anti Revival FIFA 20");
                    createdMappings.Add(mapping);
                    newlyCreated?.Add(mapping);
                    SaveMappings();
                }
                catch (Exception error) when (error is InvalidOperationException or HttpRequestException or TaskCanceledException)
                {
                    return $"{router.RouterName} refused {mapping.Protocol} {mapping.Port}: {error.Message}";
                }
            }
            return await router.VerifyMappingAsync(mapping) ? null : $"{router.RouterName} accepted {mapping.Protocol} {mapping.Port} but did not keep the mapping.";
        }

        foreach (UpnpGateway.Mapping mapping in new[] { new UpnpGateway.Mapping("TCP", BridgePort), new UpnpGateway.Mapping("UDP", QosUdpPort) })
        {
            if (await EnsureMappingAsync(mapping) is { } problem)
            {
                await RemoveMappingsAsync();
                Step("Router (UPnP)", false, NatDiagnosis.ManualForwarding(problem, routerPage, lan.Address, ForwardPorts));
                return (false, null);
            }
        }

        var mappedRelayPorts = new HashSet<int>();
        string? relayProblem = null;
        for (int first = RelayPortStart; first + 1 <= RelayPortEnd && relayProblem is null; first += 2)
        {
            var newPair = new List<UpnpGateway.Mapping>();
            foreach (int port in new[] { first, first + 1 })
            {
                relayProblem = await EnsureMappingAsync(new UpnpGateway.Mapping("UDP", port), newPair);
                if (relayProblem is not null) break;
                mappedRelayPorts.Add(port);
            }
            if (relayProblem is not null)
            {
                // A match uses both ports of a pair: drop a half-created pair, keep the earlier complete ones.
                foreach (UpnpGateway.Mapping half in newPair)
                    if (createdMappings.Remove(half)) await router.DeleteMappingAsync(half);
                SaveMappings();
            }
        }
        int mappedEnd = Fifa21RelayPortPlan.ContiguousMappedEnd(RelayPortStart, RelayPortEnd, mappedRelayPorts);
        int capacity = Fifa21RelayPortPlan.MatchCapacity(RelayPortStart, mappedEnd);
        if (capacity == 0)
        {
            await RemoveMappingsAsync();
            Step("Router (UPnP)", false, NatDiagnosis.ManualForwarding((relayProblem ?? $"{router.RouterName} did not keep the first gameplay relay pair.") +
                                         " FIFA 20 needs at least one complete UDP relay pair (31000-31001).", routerPage, lan.Address, ForwardPorts));
            return (false, null);
        }
        relayPortEndForSession = mappedEnd;
        Step("Router (UPnP)", true, $"{nat.Message} {createdMappings.Count} session mappings verified; gameplay relay UDP {RelayPortStart}-{mappedEnd} " +
                                    $"({capacity} simultaneous match(es){(relayProblem is null ? "" : "; the router refused more")}). " +
                                    "Reachability from another network is only proven when a guest joins.");
        return (true, nat.Advertise);
    }

    /// <summary>The mappings this launcher created, with its instance id as owner, so no other launcher removes them.</summary>
    private void SaveMappings()
    {
        InstanceRegistry.Current.Claim(InstanceRegistry.UpnpFifa20);
        SaveSettings(s =>
        {
            s["upnpMappings"] = new JsonArray(createdMappings.Select(m => (JsonNode)new JsonObject { ["protocol"] = m.Protocol, ["port"] = m.Port }).ToArray());
            s["upnpOwner"] = InstanceRegistry.Current.Id;
        });
    }

    private async Task RemoveMappingsAsync()
    {
        if (gateway is not null)
            foreach (UpnpGateway.Mapping mapping in createdMappings.ToList())
                await gateway.DeleteMappingAsync(mapping);
        if (createdMappings.Count > 0) Log($"Removed {createdMappings.Count} router mappings created by this launcher.");
        bool owned = createdMappings.Count > 0 || LoadSettings()["upnpOwner"]?.GetValue<string>() == InstanceRegistry.Current.Id;
        createdMappings.Clear();
        InstanceRegistry.Current.Release(InstanceRegistry.UpnpFifa20);
        if (owned) SaveSettings(s => { s.Remove("upnpMappings"); s.Remove("upnpOwner"); });
    }

    /// <summary>Launcher start: removes router mappings a crashed session left behind (only ones this launcher recorded).</summary>
    public async Task CleanupAfterCrashAsync()
    {
        try
        {
            if (IsHostRunning || LoadSettings()["upnpMappings"] is not JsonArray { Count: > 0 }) return;
            HostAddressOption? lan = GetAddressOptions().FirstOrDefault();
            if (lan is not null) await CleanupLeftoverMappingsAsync(lan.Address);
        }
        catch (Exception error) { Log("Leftover router mapping cleanup failed: " + error.Message); }
    }

    /// <summary>Removes router mappings a previous session created but could not remove (launcher crash).</summary>
    private async Task CleanupLeftoverMappingsAsync(string lanAddress)
    {
        JsonObject settings = LoadSettings();
        if (settings["upnpMappings"] is not JsonArray saved || saved.Count == 0) return;
        if (InstanceRegistry.Current.MappingsOwnedByOtherLive(settings, InstanceRegistry.UpnpFifa20))
        {
            Log("Router mappings recorded by another running launcher were left alone: they belong to its live session.");
            return;
        }
        UpnpGateway? router = await UpnpGateway.DiscoverAsync(TimeSpan.FromSeconds(3), IPAddress.Parse(lanAddress));
        if (router is null) return;
        int removed = 0;
        foreach (JsonObject item in saved.OfType<JsonObject>())
        {
            var mapping = new UpnpGateway.Mapping(item["protocol"]?.GetValue<string>() ?? "", item["port"]?.GetValue<int>() ?? 0);
            if (await router.ExistingMappingClientAsync(mapping) == router.LocalAddress.ToString())
            {
                await router.DeleteMappingAsync(mapping);
                removed++;
            }
        }
        SaveSettings(s => { s.Remove("upnpMappings"); s.Remove("upnpOwner"); });
        if (removed > 0) Log($"Removed {removed} router mappings left by a launcher that is no longer running.");
    }

    // ------------------------------------------------------------------ relay (optional)

    public string RelayStatus { get; private set; } = "";
    private string RelayTokenPath => Path.Combine(HostHome, "relay-token.txt");

    public (string Address, string Token) LoadRelaySettings()
    {
        JsonObject settings = LoadSettings();
        string address = settings["relayAddress"]?.GetValue<string>() ?? "";
        string token = Dpapi.Unprotect(settings["relayToken"]?.GetValue<string>() ?? "") ?? "";
        return (address.Trim(), token.Trim());
    }

    public void SaveRelaySettings(string address, string token)
    {
        address = address.Trim();
        token = token.Trim();
        if (address.Length > 0 && token.Length < 24) throw new InvalidOperationException("The relay token must be at least 24 characters (copy it from the relay's token file).");
        SaveSettings(s =>
        {
            s["relayAddress"] = address;
            s["relayToken"] = token.Length > 0 ? Dpapi.Protect(token) : null;
        });
        Log(address.Length > 0 ? $"Relay set to {address}." : "Relay cleared.");
    }

    /// <summary>Starts the host-side relay agent and waits until the relay accepts this host. Returns the relay's IPv4.</summary>
    private async Task<string?> StartRelayAgentAsync(string relayAddress, string token, string lanAddress)
    {
        string? relayIp;
        try { relayIp = (await Dns.GetHostAddressesAsync(relayAddress)).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)?.ToString(); }
        catch (SocketException error) { RelayStatus = "address not found: " + error.Message; return null; }
        if (relayIp is null) { RelayStatus = "no IPv4 address"; return null; }
        Directory.CreateDirectory(HostHome);
        File.WriteAllText(RelayTokenPath, token);
        string status = Path.Combine(HostHome, "relay-status.json");
        try { File.Delete(status); } catch (IOException) { }
        var start = PythonStart([], false);
        start.ArgumentList.Clear();
        start.ArgumentList.Add("-u");
        start.ArgumentList.Add(Path.Combine(runtimeRoot, "fifa20-online", "anti_revival_relay.py"));
        foreach (string a in new[] { "agent", "--relay", relayIp, "--token-file", RelayTokenPath, "--target", lanAddress, "--status", status }) start.ArgumentList.Add(a);
        var process = new Process { StartInfo = start, EnableRaisingEvents = true };
        string log = Path.Combine(LogsRoot, "relay-agent.log");
        process.OutputDataReceived += (_, a) => { if (a.Data is not null) lock (logLock) { try { File.AppendAllText(log, a.Data + Environment.NewLine); } catch (IOException) { } } };
        process.ErrorDataReceived += (_, a) => { if (a.Data is not null) lock (logLock) { try { File.AppendAllText(log, a.Data + Environment.NewLine); } catch (IOException) { } } };
        process.Start();
        job.Add(process);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        relayAgent = process;
        for (int i = 0; i < 40 && !process.HasExited; i++)
        {
            await Task.Delay(250);
            try
            {
                if (File.Exists(status) && JsonNode.Parse(File.ReadAllText(status)) is JsonObject state)
                {
                    RelayStatus = state["detail"]?.GetValue<string>() ?? "";
                    if (state["state"]?.GetValue<string>() == "connected") return relayIp;
                }
            }
            catch (Exception error) when (error is IOException or JsonException) { }
        }
        RelayStatus = process.HasExited ? "the relay agent stopped: " + string.Join(" ", TailLines(log, 2)) : $"the relay did not accept this host within 10 seconds ({RelayStatus})";
        StopRelayAgent();
        return null;
    }

    private void StopRelayAgent()
    {
        if (relayAgent is { HasExited: false })
        {
            try { relayAgent.Kill(entireProcessTree: true); relayAgent.WaitForExit(3000); } catch (Exception error) when (error is InvalidOperationException or Win32Exception) { }
        }
        relayAgent = null;
        TryDelete(RelayTokenPath);
    }

    private async Task StopNetworkAsync()
    {
        StopRelayAgent();
        await RemoveMappingsAsync();
        SessionInternet = false;
    }

    /// <summary>Guest: try the code's addresses (same-LAN first, then public/relay) with the pinned health check, then sign in.</summary>
    public async Task GuestAndPlayAsync(JoinTarget target, NetworkMode mode, string account)
    {
        if (target.IsAccountCode)
        {
            if (AccountProfiles.Problem(account) is { } problem) throw new InvalidOperationException(problem);
            target = target with { Account = account };
        }
        if (IsHostRunning || ClientRole == OnlineRole.Host)
            throw new InvalidOperationException("This PC is hosting. Press Stop & restore before joining another host as a Guest.");
        if (Interlocked.Exchange(ref playInProgress, 1) == 1) throw new InvalidOperationException("A Play action is already running.");
        try { await GuestAndPlayCoreAsync(target, mode); }
        finally { Interlocked.Exchange(ref playInProgress, 0); }
    }

    private async Task GuestAndPlayCoreAsync(JoinTarget target, NetworkMode mode)
    {
        StartSteps("Guest");
        if (!File.Exists(GamePath)) Fail("FIFA 20", "FIFA20.exe was not found. Choose it under Game launch first.");
        if (!target.HasPin || !target.HasPass) Fail("Join code", "Paste the full join code from the host (AR20:…:<pass>:<secret>).");
        string chosen = await ChooseHostAddressAsync(target, mode);
        await ConnectAndPlayAsync(target.WithHost(chosen), OnlineRole.Guest);
    }

    private async Task<string> ChooseHostAddressAsync(JoinTarget target, NetworkMode mode)
    {
        if (!VpsEdition.Enabled)
        {
            if (GetAddressOptions(mode).Count == 0) Fail("Network", NoAddressMessage(mode));
            HostAddressOption local = GetAddressOptions(mode)[0];
            Step("Network", true, $"{(mode == NetworkMode.ZeroTier ? "ZeroTier" : "LAN")} mode, this PC {local.Address} ({local.InterfaceName})");
        }
        if (mode == NetworkMode.ZeroTier && await NetworkPath.KeepZeroTierOutsideTunnelAsync() is { } path) Step("ZeroTier path", path.Ok, path.Detail);
        var ordered = AddressesForMode(target.Hosts, mode, target.PreferredHost);
        if (target.PreferredHost is not null)
            Step("Host address", true, $"trying {target.PreferredHost} before the other addresses in the invite");
        if (ordered.Count == 0) Fail(Fifa20OnlineManager.PathStep, NoHostAddressMessage(mode, target.Hosts));
        var tried = new List<string>();
        foreach (string address in ordered)
        {
            Step(Fifa20OnlineManager.PathStep, null, $"checking {address} (pinned TLS + QoS)");
            ToolResult probe = await RunToolAsync([.. ProbeArguments(address, target)], null, TimeSpan.FromSeconds(30));
            ServiceCheck? bridge = probe.Checks.FirstOrDefault(c => c.Name == "Host bridge");
            if (probe.Ok)
            {
                Step(Fifa20OnlineManager.PathStep, true, $"{address} answers ({bridge?.Detail})" + (tried.Count > 0 ? $"; not reachable: {string.Join("; ", tried)}" : ""));
                return address;
            }
            tried.Add($"{address}: {probe.Checks.FirstOrDefault(c => c.Required && !c.Ok)?.Detail ?? probe.Error}");
        }
        Fail(Fifa20OnlineManager.PathStep, VpsEdition.Enabled ? Fifa21OnlineManager.VpsUnreachable(tried) : "The host could not be reached on any of its addresses. " + string.Join(" | ", tried) +
                             " Check that the host is still hosting, that its firewall step passed, and (for internet play) that its router step or relay succeeded.");
        return "";
    }
    private async Task ConnectAndPlayAsync(JoinTarget target, OnlineRole role)
    {
        if (!(IsGuestRunning && ClientRole == role && ClientConnected))
        {
            if (IsGuestRunning && ClientRole == role) await LeaveHostAsync();
            Step("Online Client", null, $"{(role == OnlineRole.Host ? "your host player" : "guest")} signing in to {target.Host} through online_bridge.py");
            try { await JoinHostAsync(target, role); }
            catch (Exception error) { Fail("Online Client", error.Message); }
        }
        if (!ClientConnected) Fail("Online Client", role == OnlineRole.Guest ? GuestStatusDetail : HostPlayerStatus);
        if (target.IsAccountCode)
        {
            // The account is what the host's server signed in, not what the launcher shows.
            if (!string.Equals(SignedInName, target.Account, StringComparison.OrdinalIgnoreCase))
                Fail("Account", $"The host signed this PC in as '{SignedInName}' instead of '{target.Account}'.");
            Accounts.Remember(role == OnlineRole.Host, target.Account!);
            Step("Account", true, $"'{target.Account}' (persona {GuestIdentity}), confirmed by the host");
        }
        else if (role == OnlineRole.Guest)
            Step("Account", true, $"personal pass for '{SignedInName}' (an older code: the host chose this account)");
        Step("Online Client", true, $"{GuestIdentity}: FUT session, club data and Blaze verified through 127.0.0.1");

        if (!HostsRouting.Fifa20.IsInstalled())
        {
            Step("Hosts routing", null, "waiting for Windows administrator approval to add the 8 FIFA 20 entries");
            string? problem = await HostsRouting.Fifa20.InstallAsync();
            if (problem is not null) Fail("Hosts routing", problem);
        }
        HostsRouting.Fifa20.Use();
        Step("Hosts routing", true, "spring18.gosredirector.ea.com and the 7 FUT names point to this PC's Online Client (127.0.0.1)");

        await LaunchAndObserveAsync();
    }

    /// <summary>
    /// Starts FIFA 20 only after every stage above passed, then reports what the game actually did at the
    /// Online Client's listeners (observation only). Success is claimed only when FIFA 20 reaches Blaze.
    /// </summary>
    private async Task LaunchAndObserveAsync()
    {
        string events = ClientEventsPath;
        long offset = File.Exists(events) ? new FileInfo(events).Length : 0;
        if (samePcHostBridge is null && Process.GetProcessesByName("FIFA20").Length > 0)
            Fail("FIFA 20", "FIFA 20 is already running. Close it so it starts with the online routing, then press the button again.");
        if (LaunchViaSteam)
        {
            // Resolve before starting anything, so a missing shortcut fails cleanly (Odyssey 20 reference behaviour).
            (SteamLaunch.Target? steam, string? problem) = SteamLaunch.Resolve(20, GamePath);
            if (steam is null) Fail("FIFA 20", problem!);
            bool steamRunning = SteamLaunch.IsSteamRunning();
            Step("FIFA 20", null, $"asking Steam to start FIFA 20 through {steam.Description}" + (steamRunning ? "" : " (Steam is starting first)"));
            if (SteamLaunch.Start(steam) is { } startProblem) Fail("FIFA 20", startProblem);
            gameLaunched = true;
            // Steam may have to start and sign in first; the trust patch below then waits for FIFA20.exe to appear.
            Step("FIFA 20", true, $"Steam was asked to start FIFA 20 in {PlayRole} mode ({steam.Description}).");
            await ApplyOriginalTrustPatchAsync(TimeSpan.FromSeconds(steamRunning ? 120 : 240));
        }
        else
        {
            Step("FIFA 20", null, "starting the game");
            int pid;
            try
            {
                using Process? game = Process.Start(new ProcessStartInfo(GamePath) { WorkingDirectory = Path.GetDirectoryName(GamePath)!, UseShellExecute = true });
                pid = game?.Id ?? 0;
                gameLaunched = true;
                if (pid > 0) RegisterSamePcGame(pid);   // before it reaches the redirector
            }
            catch (Exception error) when (error is Win32Exception or InvalidOperationException) { Fail("FIFA 20", "Could not start FIFA20.exe: " + error.Message); return; }
            Step("FIFA 20", true, $"One FIFA20.exe started in {PlayRole} mode (PID {pid}).");
            await ApplyOriginalTrustPatchAsync(TimeSpan.FromSeconds(120));
        }

        Step("Game connection", null, "waiting for FIFA 20 to contact the Online Client (up to 3 minutes)");
        DateTime deadline = DateTime.UtcNow.AddMinutes(3);
        bool redirectorSeen = false;
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(1000);
            foreach (JsonObject item in ReadGameEvents(events, ref offset))
            {
                string target = item["target"]?.GetValue<string>() ?? "", what = item["event"]?.GetValue<string>() ?? "", detail = item["detail"]?.GetValue<string>() ?? "";
                if (target == "redirector" && what == "tcp-connect" && !redirectorSeen)
                {
                    redirectorSeen = true;
                    Step("Game connection", null, "FIFA 20 connected to the local redirector (127.0.0.1:42230); TLS handshake in progress");
                }
                if (what == "tls-handshake-failed")
                {
                    Fail("Game connection",
                        $"FIFA 20 reached the Online Client's {target} on 127.0.0.1 but rejected its TLS certificate ({detail}) even though " +
                        "the original trust patch reported success. See trust-patch.log in the log folder.");
                }
                if (target == "blaze" && what == "tcp-connect")
                {
                    Step("Game connection", true, "FIFA 20 passed the redirector TLS and connected to Blaze through the Online Client");
                    return;
                }
            }
            if (Process.GetProcessesByName("FIFA20").Length == 0 && DateTime.UtcNow > deadline.AddMinutes(-2.5))
                Fail("Game connection", "FIFA 20 closed before it contacted the Online Client.");
        }
        Fail("Game connection", redirectorSeen
            ? "FIFA 20 opened the redirector connection but did not complete it within 3 minutes."
            : "FIFA 20 did not contact the Online Client within 3 minutes (check that EA App is signed in and FIFA reached its online menu).");
    }

    private string OriginalClientRoot => Path.Combine(runtimeRoot, "fifa20-online", "runtime-source");

    /// <summary>
    /// The upstream Online Client's trust step (Connect-OnlineFUT.ps1, V61.8), unchanged: every FIFA20.exe PID is
    /// patched with runtime-source\PATCH_RUNNING_FIFA20_TRUST.py (EA's GOS 2015 CA modulus -> the Online Client's
    /// local CA modulus, in that process's memory only), retried every 0.7 s while the image loads, followed by the
    /// original focus guard, then an 8-second window for a replacement PID. Output goes to logs\trust-patch.log.
    /// </summary>
    private async Task ApplyOriginalTrustPatchAsync(TimeSpan startTimeout)
    {
        string patchScript = Path.Combine(OriginalClientRoot, "PATCH_RUNNING_FIFA20_TRUST.py");
        string guardScript = Path.Combine(OriginalClientRoot, "PATCH_RUNNING_FIFA20_FOCUS_GUARD.py");
        if (!File.Exists(patchScript) || !File.Exists(guardScript))
            Fail("Trust patch", "The original Online Client trust files are missing from this launcher build. Download the complete launcher again.");
        string trustLog = Path.Combine(LogsRoot, "trust-patch.log"), guardLog = Path.Combine(LogsRoot, "focus-guard.log");
        Step("Trust patch", null, "waiting for FIFA20.exe to load, then applying the Online Client's trust patch");

        var patched = new HashSet<int>();
        var lastAttempt = new Dictionary<int, DateTime>();
        DateTime launchDeadline = DateTime.UtcNow.Add(startTimeout);
        DateTime? handoffDeadline = null, emptySince = null;
        string guardNote = "";
        while (true)
        {
            // A same-PC guest patches only its own game: the host's FIFA 20 is already patched and playing.
            int hostGame = SamePcHostGamePid();
            Process[] all = Process.GetProcessesByName("FIFA20").Where(p => p.Id != hostGame).ToArray();
            if (all.Length > 0)
            {
                emptySince = null;
                foreach (Process candidate in all)
                {
                    int id = candidate.Id;
                    if (patched.Contains(id) || (lastAttempt.TryGetValue(id, out DateTime at) && DateTime.UtcNow - at < TimeSpan.FromMilliseconds(700))) continue;
                    lastAttempt[id] = DateTime.UtcNow;
                    (int _, string output) = await RunOriginalScriptAsync(patchScript, id, "\n");
                    AppendLog(trustLog, output);
                    if (output.Contains("OpenProcess failed", StringComparison.Ordinal))
                        Fail("Trust patch", "Windows did not let Anti Revival open FIFA20.exe to apply the trust patch. Start Anti Revival with \"Run as administrator\" and try again.");
                    if (!output.Contains("[SUCCESS] Patched", StringComparison.Ordinal)) continue;

                    (int guardExit, string guard) = await RunOriginalScriptAsync(guardScript, id, null);
                    AppendLog(guardLog, guard);
                    if (guardExit == 0 && System.Text.RegularExpressions.Regex.IsMatch(guard, @"(?m)^\[SUCCESS\] Focus"))
                        guardNote = "; focus guard active";
                    else if (guard.Contains("Unsupported FIFA20.exe SHA-256", StringComparison.Ordinal))
                        guardNote = "; focus guard not available for this FIFA20.exe build (Alt+Tab protection not guaranteed)";
                    else
                        Fail("Trust patch", $"The original focus guard rejected FIFA20.exe PID {id}; see focus-guard.log in the log folder.");
                    // AntiRevival: FUT online matches take the Admin Panel's time of day (fifaTourToD), in memory only.
                    string timeScript = Path.Combine(OriginalClientRoot, "PATCH_RUNNING_FIFA20_MATCH_TIME.py");
                    if (File.Exists(timeScript))
                    {
                        (int timeExit, string timeOutput) = await RunOriginalScriptAsync(timeScript, id, null);
                        AppendLog(Path.Combine(LogsRoot, "match-time.log"), timeOutput);
                        guardNote += timeExit == 0 ? "; match time of day active" : "; match time of day not available (see match-time.log)";
                    }
                    patched.Add(id);
                    WriteGamePidMarker(candidate);
                    RegisterSamePcGame(id);
                    handoffDeadline ??= DateTime.UtcNow.AddSeconds(8);
                    Step("Trust patch", null, $"FIFA20.exe PID {id} patched{guardNote}; watching 8 seconds for a replacement process");
                }
            }
            else if (patched.Count > 0 || lastAttempt.Count > 0)
            {
                emptySince ??= DateTime.UtcNow;
            }

            if (patched.Count == 0 && DateTime.UtcNow >= launchDeadline) break;
            if (patched.Count > 0 && emptySince is { } gone && DateTime.UtcNow - gone >= TimeSpan.FromSeconds(3)) break;
            if (handoffDeadline is { } done && DateTime.UtcNow >= done) break;
            await Task.Delay(150);
        }
        if (patched.Count == 0)
            Fail("Trust patch", lastAttempt.Count == 0
                ? (LaunchViaSteam ? $"Steam did not start FIFA20.exe within {startTimeout.TotalSeconds:0} seconds. Check that Steam is signed in and that its FIFA 20 shortcut starts the game."
                                  : $"FIFA20.exe did not start within {startTimeout.TotalSeconds:0} seconds.")
                : $"No FIFA20.exe process was trust-patched within {startTimeout.TotalSeconds:0} seconds. See trust-patch.log in the log folder.");
        if (Process.GetProcessesByName("FIFA20").Length == 0)
            Fail("Trust patch", "FIFA 20 closed right after the trust patch. See trust-patch.log in the log folder.");
        Step("Trust patch", true, $"Online Client trust patch applied to FIFA20.exe PID {string.Join(", ", patched)} (memory only, nothing on disk changed){guardNote}");
    }

    /// <summary>
    /// Connect-OnlineFUT.ps1 writes runtime\game-pid.json for every patched PID; online_bridge.py reads it to arm
    /// the original CardsDLL guards on the right process (native kit ping on /settings, match-end on /match/end).
    /// </summary>
    // ------------------------------------------------------------------ same PC: host + guest (3.0.9, FIFA 21's design)

    /// <summary>The host player's Online Client folder when the host in this code is THIS PC and another launcher's host
    /// player serves FIFA 20's local ports here; then this launcher joins through them as its own player.</summary>
    private string? samePcHostBridge;

    private string? SamePcHostBridge(JoinTarget target)
    {
        if (IsHostRunning || !GetAddressOptions().Concat(GetZeroTierOptions()).Any(o => target.Hosts.Contains(o.Address))) return null;
        string bridge = Path.Combine(HostHome, "player", "bridge");
        try
        {
            if (JsonNode.Parse(File.ReadAllText(Path.Combine(bridge, "bridge-ready.json"))) is not JsonObject ready
                || ready["role"]?.GetValue<string>() != "host" || ready["pid"]?.GetValue<int>() is not int pid) return null;
            using Process client = Process.GetProcessById(pid);
            return client.HasExited ? null : bridge;
        }
        catch (Exception error) when (error is IOException or JsonException or ArgumentException or InvalidOperationException or UnauthorizedAccessException) { return null; }
    }

    private int SamePcHostGamePid()
    {
        if (samePcHostBridge is null) return 0;
        try { return JsonNode.Parse(File.ReadAllText(Path.Combine(samePcHostBridge, "game-pid.json")))?["pid"]?.GetValue<int>() ?? 0; }
        catch (Exception error) when (error is IOException or JsonException or InvalidOperationException) { return 0; }
    }

    /// <summary>Tells the host's Online Client that this game process plays as this launcher's account.</summary>
    private void RegisterSamePcGame(int pid)
    {
        if (samePcHostBridge is null) return;
        string runtime = Path.Combine(ClientHome(OnlineRole.Guest), "bridge");
        try
        {
            JsonObject session = JsonNode.Parse(File.ReadAllText(Path.Combine(runtime, "bridge-session.json"))) as JsonObject ?? throw new JsonException("empty");
            string folder = Path.Combine(samePcHostBridge, "same-pc-guests");
            Directory.CreateDirectory(folder);
            var registration = new JsonObject
            {
                ["bridgeSession"] = session["bridgeSession"]?.GetValue<string>(), ["account"] = session["account"]?.GetValue<string>(),
                ["runtime"] = runtime, ["launcherPid"] = Environment.ProcessId,
            };
            File.WriteAllText(Path.Combine(folder, $"{pid}.json"), registration.ToJsonString());
            Log($"Same PC: FIFA20.exe PID {pid} plays as '{registration["account"]}' through the host player's Online Client.");
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException) { Log("Same PC registration failed: " + error.Message); }
    }

    private void UnregisterSamePcGames()
    {
        if (samePcHostBridge is null) return;
        string folder = Path.Combine(samePcHostBridge, "same-pc-guests"), runtime = Path.Combine(ClientHome(OnlineRole.Guest), "bridge");
        try
        {
            foreach (string file in Directory.Exists(folder) ? Directory.GetFiles(folder, "*.json") : [])
                if (JsonNode.Parse(File.ReadAllText(file))?["runtime"]?.GetValue<string>() == runtime) File.Delete(file);
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException) { Log("Same PC clean-up: " + error.Message); }
        samePcHostBridge = null;
    }

    private void WriteGamePidMarker(Process game)
    {
        string runtime = Path.Combine(ClientHome(ClientRole == OnlineRole.None ? OnlineRole.Guest : ClientRole), "bridge");
        try
        {
            Directory.CreateDirectory(runtime);
            var marker = new JsonObject { ["pid"] = game.Id, ["startedUtc"] = game.StartTime.ToUniversalTime().ToString("o") };
            File.WriteAllText(Path.Combine(runtime, "game-pid.json"), marker.ToJsonString(), Encoding.ASCII);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or Win32Exception)
        {
            Log($"game-pid.json could not be written ({error.Message}); the CardsDLL guards will fall back to the single running FIFA20.exe.");
        }
    }

    private async Task<(int ExitCode, string Output)> RunOriginalScriptAsync(string script, int pid, string? stdin)
    {
        var start = new ProcessStartInfo(PythonPath)
        {
            WorkingDirectory = OriginalClientRoot, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        start.ArgumentList.Add(script);
        start.ArgumentList.Add("--pid");
        start.ArgumentList.Add(pid.ToString(System.Globalization.CultureInfo.InvariantCulture));
        start.Environment["PYTHONIOENCODING"] = "utf-8";
        using var process = new Process { StartInfo = start };
        process.Start();
        job.Add(process);
        // The original scripts end with input(); one newline lets them exit, as Connect-OnlineFUT.ps1 does ("echo.|").
        await process.StandardInput.WriteAsync(stdin ?? "\n");
        process.StandardInput.Close();
        Task<string> output = process.StandardOutput.ReadToEndAsync(), errors = process.StandardError.ReadToEndAsync();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try { await process.WaitForExitAsync(limit.Token); }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            return (-1, $"[{Path.GetFileName(script)}] timed out after 60 seconds for PID {pid}");
        }
        return (process.ExitCode, (await output) + (await errors));
    }

    private void AppendLog(string path, string text)
    {
        lock (logLock)
        {
            try { File.AppendAllText(path, $"--- {DateTime.Now:yyyy-MM-dd HH:mm:ss}{Environment.NewLine}{text}{Environment.NewLine}"); } catch (IOException) { }
        }
    }

    private static List<JsonObject> ReadGameEvents(string path, ref long offset)
    {
        var result = new List<JsonObject>();
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length < offset) offset = 0;
            stream.Seek(offset, SeekOrigin.Begin);
            using var reader = new StreamReader(stream);
            string text = reader.ReadToEnd();
            int end = text.LastIndexOf('\n') + 1;
            foreach (string line in text[..end].Split('\n', StringSplitOptions.RemoveEmptyEntries))
                try { if (JsonNode.Parse(line) is JsonObject item) result.Add(item); } catch (JsonException) { }
            offset += System.Text.Encoding.UTF8.GetByteCount(text[..end]);
        }
        catch (IOException) { }
        return result;
    }

    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    private void Fail(string stage, string reason)
    {
        Step(stage, false, reason);
        throw new InvalidOperationException($"{stage}: {reason}");
    }

    /// <summary>Stop: Online Client, host backend and the hosts routing this launcher added.</summary>
    public async Task<string> StopPlayAsync()
    {
        if (IsGuestRunning) await LeaveHostAsync();
        if (IsHostRunning) await StopHostAsync();
        await StopNetworkAsync();
        string? problem = await HostsRouting.Fifa20.RemoveAsync();
        StartSteps("");
        Log(problem ?? HostsRouting.Fifa20.LastKeptReason ?? "Stopped; Anti Revival hosts entries removed.");
        return problem ?? "Stopped. Services are shut down and the hosts file is restored.";
    }

    // ------------------------------------------------------------------ plumbing

    private void EnsureRuntime()
    {
        if (!File.Exists(PythonPath)) throw new InvalidOperationException("The bundled Python runtime is missing. Download the complete launcher again.");
        if (!File.Exists(ServerProgramPath) && (!File.Exists(ToolPath) || !File.Exists(Path.Combine(runtimeRoot, "fifa20-online", "localfut20", "server.py"))))
            throw new InvalidOperationException("The FIFA 20 online backend is missing from this launcher build. Download the complete launcher again.");
    }

    private ProcessStartInfo PythonStart(IEnumerable<string> arguments, bool redirectStdin)
    {
        // The server program when the build has it; the Python helper otherwise (same commands and output).
        bool program = File.Exists(ServerProgramPath);
        var start = new ProcessStartInfo(program ? ServerProgramPath : PythonPath)
        {
            WorkingDirectory = Path.Combine(runtimeRoot, "fifa20-online"),
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = redirectStdin,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        if (!program)
        {
            start.ArgumentList.Add("-u");
            start.ArgumentList.Add(ToolPath);
        }
        start.Environment["PYTHONUNBUFFERED"] = "1";
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        start.Environment["PYTHONIOENCODING"] = "utf-8";
        start.Environment.Remove("ODYSSEY_SELFTEST_IDENTITIES");
        return start;
    }

    private Process StartPython(IEnumerable<string> arguments, string logPath, Action<string>? onLine, string? stdin)
    {
        var process = new Process { StartInfo = PythonStart(arguments, stdin is not null), EnableRaisingEvents = true };
        void Write(string? line)
        {
            if (line is null) return;
            lock (logLock)
            {
                try { File.AppendAllText(logPath, line + Environment.NewLine); } catch (IOException) { }
            }
            onLine?.Invoke(line);
        }
        process.OutputDataReceived += (_, args) => Write(args.Data);
        process.ErrorDataReceived += (_, args) => Write(args.Data);
        process.Start();
        job.Add(process);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        if (stdin is not null)
        {
            process.StandardInput.WriteLine(stdin);
            process.StandardInput.Close();
        }
        return process;
    }

    private async Task<ToolResult> RunToolAsync(IEnumerable<string> arguments, string? stdin, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        using var process = new Process { StartInfo = PythonStart(arguments, stdin is not null) };
        process.Start();
        job.Add(process);
        if (stdin is not null)
        {
            await process.StandardInput.WriteLineAsync(stdin);
            process.StandardInput.Close();
        }
        Task<string> stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
        Task<string> stderr = process.StandardError.ReadToEndAsync(cancellationToken);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        try { await process.WaitForExitAsync(limit.Token); }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            return new ToolResult { ExitCode = -1, Json = new JsonObject { ["ok"] = false, ["error"] = "The FIFA 20 helper timed out." } };
        }
        string output = await stdout, errors = await stderr;
        string? last = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault(line => line.StartsWith('{'));
        try
        {
            if (last is not null && JsonNode.Parse(last) is JsonObject json)
                return new ToolResult { ExitCode = process.ExitCode, Json = json };
        }
        catch (JsonException) { }
        string detail = (errors.Trim().Split('\n').LastOrDefault() ?? "").Trim();
        Log($"Helper {string.Join(' ', arguments.Take(1))} failed (exit {process.ExitCode}): {detail}");
        return new ToolResult { ExitCode = process.ExitCode, Json = new JsonObject { ["ok"] = false, ["error"] = detail.Length > 0 ? detail : $"The FIFA 20 helper failed (exit {process.ExitCode})." } };
    }

    private static async Task<(int Code, string Output)> RunPowerShellAsync(string script, TimeSpan timeout)
    {
        var start = new ProcessStartInfo(RuntimeCompatibility.GetWindowsPowerShellPath())
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (string argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", script })
            start.ArgumentList.Add(argument);
        using Process process = Process.Start(start)!;
        Task<string> output = process.StandardOutput.ReadToEndAsync();
        Task<string> errors = process.StandardError.ReadToEndAsync();
        using var limit = new CancellationTokenSource(timeout);
        try { await process.WaitForExitAsync(limit.Token); }
        catch (OperationCanceledException) { try { process.Kill(true); } catch (InvalidOperationException) { } return (-1, "timed out"); }
        return (process.ExitCode, (await output) + (await errors));
    }

    /// <summary>Runs a script through UAC. Returns 1223 when the user declines the prompt.</summary>
    private static async Task<int> RunElevatedPowerShellAsync(string script)
    {
        string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var start = new ProcessStartInfo(RuntimeCompatibility.GetWindowsPowerShellPath(),
            $"-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -EncodedCommand {encoded}")
        {
            UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden,
        };
        try
        {
            using Process? process = Process.Start(start);
            if (process is null) return -1;
            await process.WaitForExitAsync();
            return process.ExitCode;
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 1223)
        {
            return 1223;
        }
    }

    private static async Task<bool> IsTcpOpenAsync(string address, int port)
    {
        if (string.IsNullOrEmpty(address)) return false;
        try
        {
            using var client = new TcpClient(AddressFamily.InterNetwork);
            using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(800));
            await client.ConnectAsync(IPAddress.Parse(address), port, timeout.Token);
            return true;
        }
        catch (Exception error) when (error is SocketException or OperationCanceledException or FormatException)
        {
            return false;
        }
    }

    private static int SafeExitCode(Process process)
    {
        try { return process.ExitCode; } catch (InvalidOperationException) { return -1; }
    }

    private static IEnumerable<string> TailLines(string path, int count)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd().Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0).TakeLast(count).ToList();
        }
        catch (IOException) { return []; }
    }

    public string ReadLogTail(int maximumLines = 120) => string.Join(Environment.NewLine, TailLines(ActivityLogPath, maximumLines));

    public void Log(string message)
    {
        lock (logLock)
        {
            try
            {
                Directory.CreateDirectory(LogsRoot);
                File.AppendAllText(ActivityLogPath, $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}");
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private void SetHost(HostState state, string detail, IReadOnlyList<ServiceCheck> checks)
    {
        HostState = state;
        HostStatusDetail = detail;
        HostChecks = checks;
        StateChanged?.Invoke();
    }

    private void SetGuest(GuestState state, string detail, IReadOnlyList<ServiceCheck> checks)
    {
        GuestState = state;
        GuestStatusDetail = detail;
        GuestChecks = checks;
        StateChanged?.Invoke();
    }

    /// <summary>Stops hosting and the guest bridge (window closing / launcher exit).</summary>
    public void Shutdown()
    {
        hostStopRequested = true;
        guestStopRequested = true;
        if (IsHostRunning) Log("Launcher closing: stopping the host backend.");
        if (IsGuestRunning) Log("Launcher closing: leaving the host.");
        KillGuestProcess();
        KillHostProcess();
        // Router mappings and the relay agent belong to the session: remove them on exit too.
        try { Task.Run(StopNetworkAsync).Wait(TimeSpan.FromSeconds(15)); } catch (AggregateException) { }
    }

    public void Dispose()
    {
        Shutdown();
        job.Dispose();
    }
}

/// <summary>Windows job object: every child is killed if the launcher exits or crashes.</summary>
internal sealed class ChildProcessJob : IDisposable
{
    private readonly IntPtr handle;

    public ChildProcessJob()
    {
        handle = CreateJobObject(IntPtr.Zero, null);
        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
        info.BasicLimitInformation.LimitFlags = 0x2000; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
        int length = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
        IntPtr buffer = Marshal.AllocHGlobal(length);
        try
        {
            Marshal.StructureToPtr(info, buffer, false);
            SetInformationJobObject(handle, 9, buffer, (uint)length); // JobObjectExtendedLimitInformation
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    public void Add(Process process)
    {
        try { AssignProcessToJobObject(handle, process.Handle); }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception) { }
    }

    public void Dispose()
    {
        if (handle != IntPtr.Zero) CloseHandle(handle);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateJobObject(IntPtr attributes, string? name);
    [DllImport("kernel32.dll")] private static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
}

/// <summary>Windows DPAPI (current user) for remembered guest passes.</summary>
internal static class Dpapi
{
    public static string Protect(string plain)
    {
        byte[] data = Encoding.UTF8.GetBytes(plain);
        return Convert.ToBase64String(Transform(data, protect: true));
    }

    public static string? Unprotect(string protectedText)
    {
        try { return Encoding.UTF8.GetString(Transform(Convert.FromBase64String(protectedText), protect: false)); }
        catch (Exception error) when (error is FormatException or Win32Exception) { return null; }
    }

    private static byte[] Transform(byte[] input, bool protect)
    {
        var source = new DATA_BLOB { cbData = input.Length, pbData = Marshal.AllocHGlobal(input.Length) };
        var result = new DATA_BLOB();
        try
        {
            Marshal.Copy(input, 0, source.pbData, input.Length);
            bool ok = protect
                ? CryptProtectData(ref source, "Anti Revival guest pass", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0x1, ref result)
                : CryptUnprotectData(ref source, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0x1, ref result);
            if (!ok) throw new Win32Exception(Marshal.GetLastWin32Error());
            byte[] output = new byte[result.cbData];
            Marshal.Copy(result.pbData, output, 0, result.cbData);
            return output;
        }
        finally
        {
            Marshal.FreeHGlobal(source.pbData);
            if (result.pbData != IntPtr.Zero) LocalFree(result.pbData);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DATA_BLOB { public int cbData; public IntPtr pbData; }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(ref DATA_BLOB data, string description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, ref DATA_BLOB output);
    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(ref DATA_BLOB data, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, ref DATA_BLOB output);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr handle);
}
