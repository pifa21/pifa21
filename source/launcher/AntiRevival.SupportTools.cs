using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;

namespace AntiRevival.Launcher;

/// <summary>One finding of a support tool: OK (true), a problem (false) or a note/warning (null).</summary>
internal sealed record ToolStep(string Name, string Detail, bool? Ok);

/// <summary>
/// The Settings page's repair tools. Each checks first and reports what it found; anything that changes Windows (firewall
/// rules, the hosts file) asks through <paramref name="confirm"/> first and then through Windows' own approval (UAC).
/// None of them reads or changes club data (the FIFA 21 host database, accounts, settings).
/// </summary>
internal static class SupportTools
{
    /// <summary>Every TCP port a host needs free on this PC (FIFA 21 services and the FIFA 20 bridge).</summary>
    private static readonly (string Name, int Port)[] HostTcpPorts =
        [.. Fifa21OnlineManager.TcpServices.Select(service => ($"FIFA 21 {service.Name}", service.Port)), ("FIFA 20 bridge", Fifa20OnlineManager.BridgePort)];

    // ------------------------------------------------------------------ Diagnose and fix

    public static async Task<List<ToolStep>> DiagnoseAndFixAsync(string runtimeRoot, Fifa20OnlineManager fifa20, Fifa21OnlineManager fifa21,
        bool sessionActive, string joinCode, Func<string, bool> confirm)
    {
        var steps = await FixAsync(runtimeRoot, fifa20, fifa21, sessionActive, confirm);
        steps.AddRange(await FixPortsAsync(fifa20, fifa21, sessionActive, confirm));
        steps.AddRange(await FixConnectionAsync(fifa20, fifa21, joinCode));
        steps.Add(await fifa21.RepairDatabaseAsync());
        steps.Add(ScanKnownSquadErrors());
        return steps;
    }

    private static ToolStep ScanKnownSquadErrors()
    {
        string[] logs =
        [
            Path.Combine(AppPaths.Fifa21Online, "logs", "host-server.log"),
            Path.Combine(AppPaths.Fifa21Online, "logs", "fifa21-online.log"),
        ];
        var findings = new List<string>();
        foreach (string path in logs.Where(File.Exists))
        {
            try
            {
                findings.AddRange(File.ReadLines(path).Where(line => line.Contains("does not declare footballer", StringComparison.OrdinalIgnoreCase))
                    .TakeLast(5).Select(line => $"{Path.GetFileName(path)}: {line.Trim()}"));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return findings.Count == 0
            ? new("Known FIFA 21 squad error", "No recent squad/card footballer mismatch was found in the FIFA 21 logs.", true)
            : new("Known FIFA 21 squad error", "Found the old squad/card mismatch in recent logs. The database repair has been applied; retry after hosting again. " + string.Join(" | ", findings), null);
    }

    // ------------------------------------------------------------------ Fix

    public static async Task<List<ToolStep>> FixAsync(string runtimeRoot, Fifa20OnlineManager fifa20, Fifa21OnlineManager fifa21,
        bool sessionActive, Func<string, bool> confirm)
    {
        var steps = new List<ToolStep>();

        // 1. The launcher's own files.
        string completeFile = Path.Combine(runtimeRoot, RuntimeStore.CompleteName);
        string? complete = File.Exists(completeFile) ? (await File.ReadAllTextAsync(completeFile)).Trim() : null;
        bool intact = complete is not null && await RuntimeStore.VerifyAsync(runtimeRoot, complete, CancellationToken.None);
        steps.Add(new("Launcher files", intact
            ? $"All files of version {RuntimeStore.ReadVersion(runtimeRoot)?.Version.ToString() ?? "?"} match their checksums."
            : "Some launcher files are damaged or missing. Close the launcher and open it again (it re-extracts its files), or run the latest updater.", intact));

        // 2. Leftovers of a crashed session.
        if (sessionActive)
            steps.Add(new("Crashed-session cleanup", "Skipped: a session is running. Stop it first to clean up.", null));
        else
        {
            await fifa20.CleanupAfterCrashAsync();
            await fifa21.CleanupAfterCrashAsync();
            steps.Add(new("Crashed-session cleanup", "Checked for router port forwards left by a crashed session; any this launcher had created were removed (other forwards are never touched).", true));
        }

        // 3. Hosts-file entries left behind (only Anti Revival's own lines; other entries are never touched).
        foreach ((string game, HostsRouting routing) in new[] { ("FIFA 20", HostsRouting.Fifa20), ("FIFA 21", HostsRouting.Fifa21) })
        {
            if (!routing.HasOurLines()) { steps.Add(new($"{game} hosts file", "No Anti Revival entries left in the hosts file.", true)); continue; }
            if (sessionActive) { steps.Add(new($"{game} hosts file", "Anti Revival entries are present and in use by the running session.", true)); continue; }
            if (!confirm($"Anti Revival's {game} entries are still in the Windows hosts file from an earlier session.\n\nRemove them now? Windows will ask for approval. Other entries in the hosts file are not changed."))
            {
                steps.Add(new($"{game} hosts file", "Leftover Anti Revival entries were kept (you chose not to remove them).", null));
                continue;
            }
            string? problem = await routing.RemoveAsync();
            steps.Add(problem is null
                ? new($"{game} hosts file", routing.LastKeptReason ?? "Leftover Anti Revival entries removed.", routing.LastKeptReason is null ? true : null)
                : new($"{game} hosts file", problem, false));
        }

        // 4. Game files.
        foreach ((string game, string path, string exe) in new[] { ("FIFA 20", fifa20.GamePath, "FIFA20.exe"), ("FIFA 21", fifa21.GamePath, "FIFA21.exe") })
            steps.Add(File.Exists(path)
                ? new($"{game} game", $"Found: {path}", true)
                : new($"{game} game", $"{exe} was not found. Choose it under Settings → Game files (only needed for the game you play).", null));

        // 5. Background programs from an earlier session.
        List<Process> stray = sessionActive ? [] : RuntimeProcesses(includeCurrentRuntime: true);
        steps.Add(stray.Count == 0
            ? new("Background tasks", sessionActive ? "A session is running; its services are expected." : "No launcher services left running.", true)
            : new("Background tasks", $"{stray.Count} launcher service(s) still run without a session ({string.Join(", ", stray.Select(p => p.ProcessName).Distinct())}). Use Close Game & Background Tasks.", false));
        foreach (Process process in stray) process.Dispose();

        // 6. Other launchers on this PC.
        int others = InstanceRegistry.Current.Others().Count;
        steps.Add(new("Other launchers", others == 0 ? "No other Anti Revival launcher is running." : $"{others} other Anti Revival launcher(s) running on this PC (same-PC host/guest).", others == 0 ? true : null));
        return steps;
    }

    // ------------------------------------------------------------------ Fix Ports

    public static async Task<List<ToolStep>> FixPortsAsync(Fifa20OnlineManager fifa20, Fifa21OnlineManager fifa21, bool sessionActive,
        Func<string, bool> confirm)
    {
        var steps = new List<ToolStep>();

        // 1. Local ports: free unless this launcher's own session uses them.
        if (sessionActive)
            steps.Add(new("Game ports", "A session is running, so its services are using the game ports (expected).", true));
        else
        {
            HashSet<int> listening = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Select(endpoint => endpoint.Port).ToHashSet();
            Dictionary<int, string> owners = await TcpPortOwnersAsync();
            var busy = HostTcpPorts.Where(port => listening.Contains(port.Port)).ToList();
            if (busy.Count == 0) steps.Add(new("Game ports", $"All {HostTcpPorts.Length} host ports are free ({string.Join(", ", HostTcpPorts.Select(p => p.Port))}).", true));
            foreach ((string name, int port) in busy)
                steps.Add(new($"Port {port}", $"{name} port is taken by {owners.GetValueOrDefault(port, "another program")}. Close that program (or use Close Game & Background Tasks if it is an Anti Revival service), then host again.", false));
            HashSet<int> udp = IPGlobalProperties.GetIPGlobalProperties().GetActiveUdpListeners().Select(endpoint => endpoint.Port).ToHashSet();
            int[] udpBusy = [.. Enumerable.Range(Fifa21OnlineManager.RelayPortStart, Fifa21OnlineManager.RelayPortEnd - Fifa21OnlineManager.RelayPortStart + 1)
                .Append(Fifa21OnlineManager.QosUdpPort).Where(udp.Contains)];
            steps.Add(udpBusy.Length == 0
                ? new("UDP ports", $"QoS {Fifa21OnlineManager.QosUdpPort} and gameplay relay {Fifa21OnlineManager.RelayPortStart}-{Fifa21OnlineManager.RelayPortEnd} are free.", true)
                : new("UDP ports", $"UDP {string.Join(", ", udpBusy)} already in use by another program.", false));
        }

        // 2. Windows Firewall: the inbound rules a host needs (added only with your approval).
        List<HostAddressOption> lan = Fifa20OnlineManager.GetAddressOptions();
        if (lan.Count == 0) steps.Add(new("Firewall", "No LAN connection, so the firewall rules cannot be checked.", null));
        else
        {
            (bool present21, string detail21) = await fifa21.GetFirewallStatusAsync(lan[0].Address);
            if (!present21 && confirm($"{detail21}\n\n{fifa21.DescribeFirewallChange(lan[0])}\n\nAdd them now? Windows will ask for approval."))
            {
                try { steps.Add(new("FIFA 21 firewall", await fifa21.ApplyFirewallAsync(lan[0]), true)); }
                catch (Exception error) when (error is InvalidOperationException or IOException) { steps.Add(new("FIFA 21 firewall", error.Message, false)); }
            }
            else steps.Add(new("FIFA 21 firewall", present21 ? detail21 : detail21 + " They are set up automatically the next time you host (or press Fix Ports again and choose Yes).", present21 ? true : null));
            (bool present20, string detail20) = await fifa20.GetFirewallStatusAsync(internet: false);
            steps.Add(new("FIFA 20 firewall", present20 ? detail20 : detail20 + " They are set up automatically the next time you host FIFA 20.", present20 ? true : null));
        }

        // 3. Router: UPnP and the kind of NAT (read-only; nothing is forwarded here).
        if (lan.Count > 0)
        {
            var lanIp = IPAddress.Parse(lan[0].Address);
            Task<IPAddress?> internetSees = NatDiagnosis.InternetAddressAsync(lanIp, TimeSpan.FromSeconds(3));
            UpnpGateway? gateway = await UpnpGateway.DiscoverAsync(TimeSpan.FromSeconds(3), lanIp);
            UpnpGateway.WanReport wan = gateway is null ? new(null, "") : await gateway.ReadWanAsync();
            NatReport nat = NatDiagnosis.Classify(gateway?.RouterName, wan.Address, wan.Detail, await internetSees, NatDiagnosis.GatewayFor(lanIp));
            steps.Add(new("Router (UPnP)", gateway is null ? "No UPnP router answered. LAN and ZeroTier play work; internet guests need UPnP or manual port forwarding." : $"{gateway.RouterName} answers UPnP.", gateway is null ? null : true));
            steps.Add(new("Internet reachability", nat.Message, nat.TryMapping ? true : null));
        }
        return steps;
    }

    // ------------------------------------------------------------------ Fix Connection

    public static async Task<List<ToolStep>> FixConnectionAsync(Fifa20OnlineManager fifa20, Fifa21OnlineManager fifa21, string joinCode)
    {
        var steps = new List<ToolStep>();
        (bool hasLan, string status, string detail) = Fifa20OnlineManager.DescribeNetwork();
        steps.Add(new("Network adapter", $"{status}. {detail}", hasLan));

        steps.Add(await NetworkPath.KeepZeroTierOutsideTunnelAsync() is { } path
            ? new("VPN / tunnel", path.Detail, path.Ok)
            : new("VPN / tunnel", "Internet traffic does not go through a VPN or tunnel adapter.", true));

        List<HostAddressOption> zeroTier = Fifa20OnlineManager.GetZeroTierOptions();
        steps.Add(new("ZeroTier", zeroTier.Count == 0 ? "Not connected (only needed when you play over ZeroTier)." : "Connected: " + string.Join(", ", zeroTier.Select(o => o.Address)), zeroTier.Count == 0 ? null : true));

        foreach ((string game, HostsRouting routing) in new[] { ("FIFA 20", HostsRouting.Fifa20), ("FIFA 21", HostsRouting.Fifa21) })
        {
            List<string> conflicts = routing.Conflicts();
            steps.Add(conflicts.Count == 0
                ? new($"{game} hosts file", "No other program redirects the game's server names.", true)
                : new($"{game} hosts file", "Other entries send the game's names elsewhere (left untouched; remove them yourself if you added them): " + string.Join(" | ", conflicts), false));
        }

        List<HostAddressOption> lan = Fifa20OnlineManager.GetAddressOptions();
        if (lan.Count > 0)
        {
            IPAddress? seen = await NatDiagnosis.InternetAddressAsync(IPAddress.Parse(lan[0].Address), TimeSpan.FromSeconds(3));
            steps.Add(new("Internet", seen is null ? "No answer from the internet (STUN). LAN play still works; check your router or internet connection." : "Internet connection works.", seen is null ? null : true));
        }

        string code = joinCode.Trim();
        if (code.Length == 0)
            steps.Add(new("Host check", "Paste a host's code on the Play page to also test the path to that host.", null));
        else if (code.StartsWith("AR21:", StringComparison.OrdinalIgnoreCase))
        {
            IReadOnlyList<string> hosts;
            try { hosts = Fifa21OnlineManager.ParseCode(code); }
            catch (FormatException error) { steps.Add(new("Host code", error.Message, false)); return steps; }
            foreach (string host in hosts)
            {
                IReadOnlyList<ServiceCheck> checks = await fifa21.CheckHostAsync(host);
                ServiceCheck? failed = checks.FirstOrDefault(check => check.Required && !check.Ok);
                steps.Add(failed is null
                    ? new($"Host {host}", "Every required FIFA 21 service answers.", true)
                    : new($"Host {host}", $"{failed.Name}: {failed.Detail}", false));
            }
        }
        else
        {
            try
            {
                JoinTarget target = JoinTarget.Parse(code);
                foreach (string host in target.Hosts)
                {
                    bool open = await NetProbe.IsTcpOpenAsync(host, target.Port, 2500);
                    steps.Add(new($"Host {host}", open ? $"The FIFA 20 host answers on TCP {target.Port}." : $"No answer on TCP {target.Port}: the host is not hosting, or its firewall/router blocks it.", open));
                }
            }
            catch (FormatException error) { steps.Add(new("Host code", error.Message, false)); }
        }
        return steps;
    }

    // ------------------------------------------------------------------ Close Game & Background Tasks

    public static async Task<List<ToolStep>> CloseGameAsync(Fifa20OnlineManager fifa20, Fifa21OnlineManager fifa21)
    {
        var steps = new List<ToolStep>();
        // 1. Stop this launcher's sessions the normal way (restores the hosts file, router forwards and the game's trust state).
        if (fifa20.IsHostRunning || fifa20.IsGuestRunning || fifa20.HostsRoutingActive)
            steps.Add(new("FIFA 20 session", await fifa20.StopPlayAsync(), true));
        if (fifa21.IsHostRunning || fifa21.IsGuestConnected || fifa21.HostsRoutingActive)
            steps.Add(new("FIFA 21 session", await fifa21.StopPlayAsync(), true));
        if (steps.Count == 0) steps.Add(new("Sessions", "No session was running in this launcher.", true));

        // 2. Programs of other launchers on this PC are theirs: leave them alone.
        int others = InstanceRegistry.Current.Others().Count;
        if (others > 0)
        {
            steps.Add(new("Other launchers", $"{others} other Anti Revival launcher(s) run on this PC; their game and services were left running. Close them from their own window.", null));
            return steps;
        }

        // 3. The games and any leftover launcher service.
        var closed = new List<string>();
        foreach (string name in new[] { "FIFA21", "FIFA20" })
            foreach (Process game in Process.GetProcessesByName(name))
                using (game)
                    if (await StopAsync(game)) closed.Add($"{name}.exe ({game.Id})");
        foreach (Process service in RuntimeProcesses(includeCurrentRuntime: true))
            using (service)
                if (await StopAsync(service)) closed.Add($"{service.ProcessName} ({service.Id})");
        steps.Add(new("Game and background tasks", closed.Count == 0 ? "Nothing else was running." : "Closed: " + string.Join(", ", closed), true));
        return steps;
    }

    private static async Task<bool> StopAsync(Process process)
    {
        try
        {
            if (process.HasExited) return false;
            process.CloseMainWindow();
            if (!process.WaitForExit(3000)) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            return true;
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or TimeoutException) { return false; }
    }

    /// <summary>Programs started from the launcher's runtime folders (its Python, servers and PostgreSQL), except this launcher.</summary>
    private static List<Process> RuntimeProcesses(bool includeCurrentRuntime)
    {
        string root = Path.GetFullPath(RuntimeStore.ComponentsRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var found = new List<Process>();
        foreach (Process process in Process.GetProcesses())
        {
            string? path = null;
            try { if (process.Id != Environment.ProcessId) path = process.MainModule?.FileName; }
            catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException) { }
            if (path is not null && path.StartsWith(root, StringComparison.OrdinalIgnoreCase)) found.Add(process);
            else process.Dispose();
        }
        return found;
    }

    /// <summary>Which program listens on each TCP port (from netstat), as "name (PID n)".</summary>
    private static async Task<Dictionary<int, string>> TcpPortOwnersAsync()
    {
        var owners = new Dictionary<int, string>();
        try
        {
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "netstat.exe"), "-ano -p TCP")
            { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
            using Process netstat = Process.Start(start)!;
            string output = await netstat.StandardOutput.ReadToEndAsync();
            await netstat.WaitForExitAsync();
            foreach (string line in output.Split('\n'))
            {
                string[] parts = line.Split((char[])[' ', '\t', '\r'], StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 5 || parts[0] != "TCP" || parts[3] != "LISTENING") continue;
                if (!int.TryParse(parts[1][(parts[1].LastIndexOf(':') + 1)..], out int port) || !int.TryParse(parts[4], out int pid) || owners.ContainsKey(port)) continue;
                try { using Process owner = Process.GetProcessById(pid); owners[port] = $"{owner.ProcessName} (PID {pid})"; }
                catch (ArgumentException) { owners[port] = $"PID {pid}"; }
            }
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or IOException or InvalidOperationException) { }
        return owners;
    }
}
