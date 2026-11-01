using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace AntiRevival.Launcher;

/// <summary>Inbound Windows Firewall rules for a host, scoped to one address and its network.</summary>
internal static class HostFirewall
{
    public sealed record Rule(string Name, string Protocol, string Ports);

    public static async Task<(bool Present, string Detail)> GetStatusAsync(string group, string address, int expectedRules)
    {
        string script = $"$r = Get-NetFirewallRule -Group '{group}' -ErrorAction SilentlyContinue; " +
                        "if (-not $r) { 'NONE' } else { $r | ForEach-Object { $_.DisplayName + '|' + $_.Enabled + '|' + $_.Description } }";
        (int code, string output) = await PowerShell.RunAsync(script, TimeSpan.FromSeconds(30));
        if (code != 0) return (false, "Could not read Windows Firewall rules: " + output.Trim());
        string[] lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length == 0 || lines[0] == "NONE") return (false, "No Anti Revival inbound rules exist yet.");
        bool ok = lines.Length >= expectedRules && lines.All(line => line.Contains("|True|", StringComparison.Ordinal) && line.Contains(address, StringComparison.Ordinal));
        return ok
            ? (true, $"{lines.Length} inbound rules allow the host ports on {address} from its network only.")
            : (false, $"{lines.Length} Anti Revival rules exist, but they are for a different address, incomplete or disabled. Apply them again for {address}.");
    }

    public static string Describe(string group, HostAddressOption address, IEnumerable<Rule> rules) =>
        $"Windows will ask for administrator approval to add these inbound rules (group \"{group}\"):\n\n" +
        string.Join("\n", rules.Select(rule => $"  • {rule.Protocol} {rule.Ports}  – {rule.Name}")) +
        $"\n\nThey apply only to this PC's address {address.Address} and only accept traffic from {address.RemoteSubnet} " +
        $"(your local network). Nothing else is opened, and \"Remove rules\" deletes them.";

    public static async Task<int> ApplyAsync(string group, string displayPrefix, HostAddressOption address, IEnumerable<Rule> rules)
    {
        string description = $"{displayPrefix} on {address.Address} (from {address.RemoteSubnet})";
        var script = new StringBuilder();
        script.Append($"$ErrorActionPreference='Stop'; Remove-NetFirewallRule -Group '{group}' -ErrorAction SilentlyContinue; ");
        script.Append($"$common = @{{ Direction='Inbound'; Action='Allow'; Profile='Any'; Group='{group}'; LocalAddress='{address.Address}'; RemoteAddress='{address.RemoteSubnet}'; Description='{description}' }}; ");
        foreach (Rule rule in rules)
            script.Append($"New-NetFirewallRule @common -DisplayName '{displayPrefix} {rule.Name} ({rule.Protocol} {rule.Ports})' -Protocol {rule.Protocol} -LocalPort {string.Join(",", rule.Ports.Split(',').Select(p => "'" + p.Trim() + "'"))} | Out-Null; ");
        return await PowerShell.RunElevatedAsync(script.ToString());
    }

    // Scope-based variant used by the automatic Play workflow: no fixed local address (it can change between
    // sessions); remote scope is LocalSubnet for LAN-only sessions and Any when the router forwards the ports.
    public static async Task<(bool Present, string Detail)> GetScopedStatusAsync(string group, bool internet)
    {
        string script = $"$r = Get-NetFirewallRule -Group '{group}' -ErrorAction SilentlyContinue; " +
                        "if (-not $r) { 'NONE' } else { $r | ForEach-Object { $_.DisplayName + '|' + $_.Enabled + '|' + $_.Description } }";
        (int code, string output) = await PowerShell.RunAsync(script, TimeSpan.FromSeconds(30));
        if (code != 0) return (false, "Could not read Windows Firewall rules: " + output.Trim());
        string[] lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length == 0 || lines[0] == "NONE") return (false, "No Anti Revival inbound rules exist yet.");
        bool any = lines.All(l => l.Contains("scope=Any", StringComparison.Ordinal)), subnet = lines.All(l => l.Contains("scope=LocalSubnet", StringComparison.Ordinal));
        bool ok = lines.All(l => l.Contains("|True|", StringComparison.Ordinal)) && (any || (!internet && subnet));
        return ok ? (true, $"{lines.Length} inbound rules in place ({(any ? "from any address" : "from your local network only")}).")
                  : (false, "The Anti Revival rules are missing, disabled or too narrow for this session.");
    }

    public static string DescribeScoped(string group, IEnumerable<Rule> rules, bool internet) =>
        $"Windows will ask for administrator approval to add these inbound rules (group \"{group}\"):\n\n" +
        string.Join("\n", rules.Select(rule => $"  • {rule.Protocol} {rule.Ports}  – {rule.Name}")) + "\n\n" +
        (internet ? "They accept guests from any address, because this session is reachable from the internet through your router."
                  : "They accept guests from your local network only.") + " Nothing else is opened.";

    public static Task<int> ApplyScopedAsync(string group, string displayPrefix, IEnumerable<Rule> rules, bool internet)
    {
        string scope = internet ? "Any" : "LocalSubnet";
        var script = new StringBuilder();
        script.Append($"$ErrorActionPreference='Stop'; Remove-NetFirewallRule -Group '{group}' -ErrorAction SilentlyContinue; ");
        script.Append($"$common = @{{ Direction='Inbound'; Action='Allow'; Profile='Any'; Group='{group}'; RemoteAddress='{scope}'; Description='{displayPrefix} v2 scope={scope}' }}; ");
        foreach (Rule rule in rules)
            script.Append($"New-NetFirewallRule @common -DisplayName '{displayPrefix} {rule.Name} ({rule.Protocol} {rule.Ports})' -Protocol {rule.Protocol} -LocalPort {string.Join(",", rule.Ports.Split(',').Select(p => "'" + p.Trim() + "'"))} | Out-Null; ");
        return PowerShell.RunElevatedAsync(script.ToString());
    }

    public static Task<int> RemoveAsync(string group) =>
        PowerShell.RunElevatedAsync($"Remove-NetFirewallRule -Group '{group}' -ErrorAction SilentlyContinue; exit 0");
}

internal static class PowerShell
{
    public static async Task<(int Code, string Output)> RunAsync(string script, TimeSpan timeout)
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
    public static async Task<int> RunElevatedAsync(string script)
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
}

/// <summary>Protocol-level probes shared by the FIFA 20 and FIFA 21 pages.</summary>
internal static class NetProbe
{
    public static async Task<bool> IsTcpOpenAsync(string address, int port, int timeoutMs = 800)
    {
        try
        {
            using var client = new TcpClient(AddressFamily.InterNetwork);
            using var timeout = new CancellationTokenSource(timeoutMs);
            await client.ConnectAsync(IPAddress.Parse(address), port, timeout.Token);
            return true;
        }
        catch (Exception error) when (error is SocketException or OperationCanceledException or FormatException)
        {
            return false;
        }
    }

    /// <summary>Fire2 Util.Ping (component 9, command 2); the reply header must echo the component/command.</summary>
    /// <param name="source">The local address to connect from (a same-PC guest's own loopback address), or null.</param>
    public static async Task<string> BlazePingAsync(string address, int port, IPAddress? source = null)
    {
        byte[] ping = [0, 0, 0, 0, 0, 0, 0, 9, 0, 2, 0, 0, 77, 0x80, 0, 0];
        using var client = new TcpClient(AddressFamily.InterNetwork);
        if (source is not null) client.Client.Bind(new IPEndPoint(source, 0));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await client.ConnectAsync(IPAddress.Parse(address), port, timeout.Token);
        NetworkStream stream = client.GetStream();
        await stream.WriteAsync(ping, timeout.Token);
        byte[] head = new byte[16];
        await stream.ReadExactlyAsync(head, timeout.Token);
        int component = head[6] << 8 | head[7], command = head[8] << 8 | head[9];
        if (component != 9 || command != 2) throw new InvalidDataException($"unexpected Fire2 reply (component {component}, command {command})");
        return $"{address}:{port} Fire2 Util.Ping answered" + (source is null ? "" : $" (from {source})");
    }

    /// <summary>DirtySDK QoS latency probe (request id 1 / secret 0); the 30-byte reply carries the address the host saw.</summary>
    public static async Task<string> QosUdpAsync(string address, int port, IPAddress? source = null)
    {
        byte[] probe = new byte[18];
        probe[7] = 1;
        Random.Shared.NextBytes(probe.AsSpan(12));
        using var udp = source is null ? new UdpClient(AddressFamily.InterNetwork) : new UdpClient(new IPEndPoint(source, 0));
        var watch = Stopwatch.StartNew();
        await udp.SendAsync(probe, new IPEndPoint(IPAddress.Parse(address), port));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        UdpReceiveResult reply = await udp.ReceiveAsync(timeout.Token);
        byte[] data = reply.Buffer;
        if (data.Length != 30 || !data.AsSpan(0, 18).SequenceEqual(probe))
            throw new InvalidDataException($"unexpected QoS reply ({data.Length} bytes)");
        return $"{address}:{port}/udp rtt={watch.Elapsed.TotalMilliseconds:0.0} ms; host sees this PC as {new IPAddress(data.AsSpan(20, 4))}";
    }

    /// <summary>One HTTP exchange; never uses the system proxy (proxies break LAN addresses).</summary>
    public static async Task<(int Status, string Body, HttpResponseMessage Response)> HttpAsync(HttpMethod method, string url, string? json = null,
        IDictionary<string, string>? headers = null)
    {
        using var handler = new HttpClientHandler { UseProxy = false };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        using var request = new HttpRequestMessage(method, url);
        if (json is not null) request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        foreach (var header in headers ?? new Dictionary<string, string>()) request.Headers.TryAddWithoutValidation(header.Key, header.Value);
        HttpResponseMessage response = await client.SendAsync(request);
        string body = await response.Content.ReadAsStringAsync();
        return ((int)response.StatusCode, body, response);
    }

    /// <summary>TLS handshake + one request to a FIFA 21 GOS redirector; returns the advertised Blaze endpoint.</summary>
    public static async Task<string> RedirectorAsync(string address, int port)
    {
        using var client = new TcpClient(AddressFamily.InterNetwork);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await client.ConnectAsync(IPAddress.Parse(address), port, timeout.Token);
        // The redirector's certificate is a locally generated EA-named leaf; it is inspected, not trusted.
        using var tls = new SslStream(client.GetStream(), false, (_, _, _, _) => true);
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "spring18.gosredirector.ea.com",
            EnabledSslProtocols = System.Security.Authentication.SslProtocols.Tls12,
        }, timeout.Token);
        string subject = tls.RemoteCertificate is null ? "?" : new X509Certificate2(tls.RemoteCertificate).GetNameInfo(X509NameType.SimpleName, false);
        byte[] request = Encoding.ASCII.GetBytes("POST /redirector/getServerInstance HTTP/1.1\r\nHost: spring18.gosredirector.ea.com\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
        await tls.WriteAsync(request, timeout.Token);
        using var reader = new StreamReader(tls, Encoding.ASCII);
        string response = await reader.ReadToEndAsync(timeout.Token);
        string hostName = Between(response, "<hostname>", "</hostname>"), blazePort = Between(response, "<port>", "</port>");
        if (!response.StartsWith("HTTP/1.1 200", StringComparison.Ordinal) || blazePort.Length == 0)
            throw new InvalidDataException("the redirector did not return a server instance");
        return $"TLS ok (certificate {subject}), sends FIFA to Blaze {hostName}:{blazePort}";
    }

    private static string Between(string text, string start, string end)
    {
        int a = text.IndexOf(start, StringComparison.Ordinal);
        if (a < 0) return "";
        a += start.Length;
        int b = text.IndexOf(end, a, StringComparison.Ordinal);
        return b < 0 ? "" : text[a..b];
    }
}

/// <summary>
/// Forwards local loopback ports to a remote host (TCP and UDP). FIFA 21's redirector and QoS
/// discovery always point the game at 127.0.0.1, so a Guest PC needs these listeners to reach a Host.
/// </summary>
internal sealed class PortForwarder : IDisposable
{
    private readonly IPAddress remote;
    private readonly CancellationTokenSource stop = new();
    private readonly List<TcpListener> listeners = [];
    private readonly List<UdpClient> udpSockets = [];
    private readonly ConcurrentBag<IDisposable> connections = [];
    public List<string> Skipped { get; } = [];
    public List<string> Active { get; } = [];
    public long Connections;
    public Action<string>? Log { get; set; }
    /// <summary>Raised for every new local TCP connection (port), so the launcher can observe what the game reaches.</summary>
    public Action<int>? Connected { get; set; }

    /// <summary>
    /// Optional per-connection route: given the local client endpoint, the port and whether it is UDP, returns where to
    /// forward it and which local source address to use (null: the usual remote, any source). Used on a host PC that
    /// also runs a same-PC guest game, so each game reaches the server as its own player.
    /// </summary>
    public Func<IPEndPoint, int, bool, (IPAddress Remote, IPAddress? Source)?>? Route { get; set; }

    private (IPAddress Remote, IPAddress? Source) RouteOf(IPEndPoint client, int port, bool udp)
    {
        try { if (Route?.Invoke(client, port, udp) is { } chosen) return chosen; }
        catch (Exception error) { Log?.Invoke($"Forward route for {client} ({(udp ? "UDP" : "TCP")} {port}) failed, using {remote}: {error.Message}"); }
        return (remote, null);
    }

    /// <summary>The remote TCP port for a local one (the VPS publishes FIFA 21's services on other ports, see VpsEdition).</summary>
    public Func<int, int>? RemotePort { get; set; }

    public PortForwarder(string remoteAddress) => remote = IPAddress.Parse(remoteAddress);

    /// <param name="skipIfLocalAlreadyServes">If a port is already served on 127.0.0.1 by the host on this same PC, it is left to that service.</param>
    public void Start(IEnumerable<int> tcpPorts, IEnumerable<int> udpPorts, bool skipIfLocalAlreadyServes)
    {
        foreach (int port in tcpPorts)
        {
            var listener = new TcpListener(IPAddress.Loopback, port);
            try { listener.Start(); }
            catch (SocketException error) when (error.SocketErrorCode == SocketError.AddressAlreadyInUse && skipIfLocalAlreadyServes)
            {
                Skipped.Add($"TCP {port}");
                continue;
            }
            catch (SocketException error)
            {
                Dispose();
                throw new InvalidOperationException($"Local TCP port {port} is already in use ({error.SocketErrorCode}). Stop FIFA 21 Local services or other FIFA tools, then connect again.");
            }
            listeners.Add(listener);
            Active.Add($"TCP {port}");
            _ = AcceptLoopAsync(listener, port);
        }
        foreach (int port in udpPorts)
        {
            UdpClient socket;
            try { socket = new UdpClient(new IPEndPoint(IPAddress.Loopback, port)); }
            catch (SocketException error) when (error.SocketErrorCode == SocketError.AddressAlreadyInUse && skipIfLocalAlreadyServes)
            {
                Skipped.Add($"UDP {port}");
                continue;
            }
            catch (SocketException error)
            {
                Dispose();
                throw new InvalidOperationException($"Local UDP port {port} is already in use ({error.SocketErrorCode}).");
            }
            udpSockets.Add(socket);
            Active.Add($"UDP {port}");
            _ = UdpLoopAsync(socket, port);
        }
    }

    private async Task AcceptLoopAsync(TcpListener listener, int port)
    {
        while (!stop.IsCancellationRequested)
        {
            TcpClient local;
            try { local = await listener.AcceptTcpClientAsync(stop.Token); }
            catch (Exception) { return; }
            _ = PipeAsync(local, port);
        }
    }

    private async Task PipeAsync(TcpClient local, int port)
    {
        (IPAddress target, IPAddress? source) = local.Client.RemoteEndPoint is IPEndPoint client ? RouteOf(client, port, udp: false) : (remote, null);
        var upstream = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
        if (source is not null) upstream.Client.Bind(new IPEndPoint(source, 0));
        local.NoDelay = true;
        connections.Add(local);
        connections.Add(upstream);
        Interlocked.Increment(ref Connections);
        try { Connected?.Invoke(port); } catch (Exception) { }
        try
        {
            await upstream.ConnectAsync(target, RemotePort?.Invoke(port) ?? port, stop.Token);
            NetworkStream a = local.GetStream(), b = upstream.GetStream();
            Task one = a.CopyToAsync(b, stop.Token), two = b.CopyToAsync(a, stop.Token);
            await Task.WhenAny(one, two);
        }
        catch (Exception error) when (error is SocketException or IOException or OperationCanceledException or ObjectDisposedException)
        {
            if (!stop.IsCancellationRequested) Log?.Invoke($"Forward TCP {port} to {target}: {error.Message}");
        }
        finally
        {
            local.Dispose();
            upstream.Dispose();
        }
    }

    /// <summary>One upstream socket per local client endpoint, so replies return to the right sender.</summary>
    private async Task UdpLoopAsync(UdpClient local, int port)
    {
        var peers = new ConcurrentDictionary<IPEndPoint, (UdpClient Socket, IPEndPoint Target)>();
        while (!stop.IsCancellationRequested)
        {
            UdpReceiveResult received;
            try { received = await local.ReceiveAsync(stop.Token); }
            catch (Exception) { return; }
            (UdpClient upstream, IPEndPoint target) = peers.GetOrAdd(received.RemoteEndPoint, client =>
            {
                (IPAddress to, IPAddress? source) = RouteOf(client, port, udp: true);
                var socket = source is null ? new UdpClient(AddressFamily.InterNetwork) : new UdpClient(new IPEndPoint(source, 0));
                connections.Add(socket);
                _ = ReplyLoopAsync(socket, local, client);
                return (socket, new IPEndPoint(to, port));
            });
            try { await upstream.SendAsync(received.Buffer, target, stop.Token); }
            catch (Exception error) when (error is SocketException or OperationCanceledException or ObjectDisposedException) { }
        }
    }

    private async Task ReplyLoopAsync(UdpClient upstream, UdpClient local, IPEndPoint client)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                UdpReceiveResult reply = await upstream.ReceiveAsync(stop.Token);
                await local.SendAsync(reply.Buffer, client, stop.Token);
            }
            catch (Exception) { return; }
        }
    }

    public void Dispose()
    {
        stop.Cancel();
        foreach (TcpListener listener in listeners) { try { listener.Stop(); } catch (SocketException) { } }
        foreach (UdpClient socket in udpSockets) socket.Dispose();
        foreach (IDisposable connection in connections) { try { connection.Dispose(); } catch (Exception) { } }
        listeners.Clear();
        udpSockets.Clear();
    }
}
