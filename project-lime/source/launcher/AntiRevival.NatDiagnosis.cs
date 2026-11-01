using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace AntiRevival.Launcher;

/// <summary>Why internet guests can or cannot reach this host directly.</summary>
internal enum NatVerdict { Open, NoUpnp, WanUnknown, DoubleNat, CarrierGradeNat, UpstreamNat }

/// <param name="TryMapping">Whether creating router port mappings can help.</param>
/// <param name="Advertise">The internet address to put in the join code when the mappings succeed.</param>
internal sealed record NatReport(NatVerdict Verdict, string Message, bool TryMapping, IPAddress? Advertise);

/// <summary>
/// Tells apart the reasons a home host is not reachable from the internet, from two read-only facts: what the router says
/// its internet (WAN) address is (UPnP), and what address the internet actually sees this PC as (one STUN request,
/// sent from the LAN address, so a VPN on this PC does not change the answer). Nothing is configured here.
/// </summary>
internal static class NatDiagnosis
{
    public static readonly (string Host, int Port)[] StunServers = [("stun.l.google.com", 19302), ("stun.cloudflare.com", 3478)];

    public static bool IsCarrierGrade(IPAddress address) { byte[] b = address.GetAddressBytes(); return b[0] == 100 && b[1] is >= 64 and <= 127; }

    /// <param name="routerPage">This PC's default gateway (the router's own page), shown in the fix steps.</param>
    /// <param name="thisPc">This PC's LAN address and <paramref name="forwardPorts"/> the game's ports, for manual forwarding.</param>
    public static NatReport Classify(string? routerName, IPAddress? routerWan, string routerDetail, IPAddress? internetSees,
                                     IPAddress? routerPage = null, string thisPc = "", string forwardPorts = "")
    {
        string router = routerName ?? "your router";
        string seen = internetSees is null ? "" : $" The internet sees this connection as {internetSees}.";
        string otherwise = "Or skip the router: let a friend whose Router step shows OK host, or use ZeroTier on both PCs.";
        if (routerName is null)
            return new NatReport(NatVerdict.NoUpnp, HowToFix(
                "Your router did not answer UPnP (it is switched off or not supported), so the launcher cannot open the ports internet guests need." + seen,
                [$"Open {Page(routerPage)} and sign in (the password is often on a sticker under the router).",
                 "Find the UPnP setting (often under Advanced, NAT, Network or Gaming), turn on UPnP and save.",
                 "Press Host & Play again.",
                 .. forwardPorts.Length > 0
                     ? new[] { $"No UPnP setting? Under Port Forwarding (or Virtual Server), forward {forwardPorts} to this PC ({thisPc}), then press Host & Play again." }
                     : [],
                 otherwise]), false, null);
        if (routerWan is null)
            return new NatReport(NatVerdict.WanUnknown,
                $"{router} answered UPnP but did not give its internet address ({(routerDetail.Length > 0 ? routerDetail : "no answer")})." + seen +
                (internetSees is null
                    ? " The launcher could not learn the public address either, so internet guests cannot be offered one."
                    : " The launcher tries the port mappings anyway and offers that address; whether it is reachable is only proven when an internet guest joins."),
                internetSees is not null, internetSees);
        if (IsCarrierGrade(routerWan))
            return new NatReport(NatVerdict.CarrierGradeNat, HowToFix(
                $"{router}'s internet side is {routerWan}: your internet provider shares one public address between many customers " +
                "(carrier-grade NAT)." + seen + " No router or PC setting can open ports through it.",
                ["Ask your internet provider for a public IPv4 address (also called a static or real IP), then press Host & Play again.",
                 otherwise]), false, null);
        if (UpnpGateway.IsNonPublic(routerWan))
            return new NatReport(NatVerdict.DoubleNat, HowToFix(
                $"{router}'s internet side is {routerWan}, a private address: it is connected behind another router or the provider's modem (double NAT)." + seen,
                ["Find the provider's modem (the box the internet line plugs into) and open its page (the address is usually on its sticker).",
                 $"Put the modem in bridge mode, or turn on UPnP on the modem too, or set the modem's DMZ (or port forwarding) to {routerWan}.",
                 "Press Host & Play again.",
                 otherwise]), false, null);
        if (internetSees is not null && !internetSees.Equals(routerWan))
            return new NatReport(NatVerdict.UpstreamNat, HowToFix(
                $"{router} reports the internet address {routerWan}, but the internet sees this connection as {internetSees}: " +
                "the provider puts another NAT in front of the router (carrier-grade NAT), so forwarded ports do not reach it.",
                ["Ask your internet provider for a public IPv4 address (also called a static or real IP), then press Host & Play again.",
                 otherwise]), false, null);
        return new NatReport(NatVerdict.Open, $"{router}: public address {routerWan}" +
            (internetSees is null ? " (not confirmed from outside)" : ", confirmed from outside") + ".", true, routerWan);
    }

    /// <summary>A problem, then numbered fix steps on their own lines (step details wrap and keep line breaks).</summary>
    public static string HowToFix(string problem, IEnumerable<string> steps) =>
        problem + "\nHow to fix:\n" + string.Join("\n", steps.Select((step, i) => $"{i + 1}. {step}"));

    /// <summary>The fix when the router refused or lost one of the game's port forwards.</summary>
    public static string ManualForwarding(string problem, IPAddress? routerPage, string thisPc, string forwardPorts) => HowToFix(problem,
        [$"Open {Page(routerPage)} and sign in (the password is often on a sticker under the router).",
         $"Under Port Forwarding (or Virtual Server), forward {forwardPorts} to this PC ({thisPc}). Delete any old rule that sends these ports to another PC.",
         "Press Host & Play again.",
         "Or skip the router: let a friend whose Router step shows OK host, or use ZeroTier on both PCs."]);

    private static string Page(IPAddress? routerPage) =>
        routerPage is null ? "your router's page in a browser (its address is the Default Gateway shown by ipconfig)" : $"http://{routerPage} in a browser";

    /// <summary>This PC's default gateway on the network of <paramref name="lan"/>: the router's own page.</summary>
    public static IPAddress? GatewayFor(IPAddress lan) =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Select(adapter => adapter.GetIPProperties())
            .Where(properties => properties.UnicastAddresses.Any(unicast => unicast.Address.Equals(lan)))
            .SelectMany(properties => properties.GatewayAddresses.Select(gateway => gateway.Address))
            .FirstOrDefault(address => address.AddressFamily == AddressFamily.InterNetwork && !address.Equals(IPAddress.Any));
    /// <summary>The address the internet sees for traffic leaving through <paramref name="lan"/> (STUN binding request), or null.</summary>
    public static async Task<IPAddress?> InternetAddressAsync(IPAddress lan, TimeSpan timeout)
    {
        foreach ((string host, int port) in StunServers)
        {
            try
            {
                IPAddress? server = (await Dns.GetHostAddressesAsync(host)).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
                if (server is null) continue;
                using var udp = new UdpClient(new IPEndPoint(lan, 0));
                byte[] request = new byte[20];
                request[1] = 0x01;                                                     // Binding request
                request[4] = 0x21; request[5] = 0x12; request[6] = 0xA4; request[7] = 0x42; // magic cookie
                System.Security.Cryptography.RandomNumberGenerator.Fill(request.AsSpan(8, 12));
                await udp.SendAsync(request, new IPEndPoint(server, port));
                using var limit = new CancellationTokenSource(timeout);
                UdpReceiveResult reply = await udp.ReceiveAsync(limit.Token);
                if (ParseBindingResponse(reply.Buffer, request.AsSpan(8, 12)) is { } address) return address;
            }
            catch (Exception error) when (error is SocketException or OperationCanceledException) { }
        }
        return null;
    }

    /// <summary>The IPv4 XOR-MAPPED-ADDRESS (or MAPPED-ADDRESS) of a STUN binding success response for this transaction.</summary>
    public static IPAddress? ParseBindingResponse(byte[] data, ReadOnlySpan<byte> transaction)
    {
        if (data.Length < 20 || data[0] != 0x01 || data[1] != 0x01 || !data.AsSpan(8, 12).SequenceEqual(transaction)) return null;
        int length = (data[2] << 8) | data[3], offset = 20;
        IPAddress? mapped = null;
        while (offset + 4 <= Math.Min(data.Length, 20 + length))
        {
            int type = (data[offset] << 8) | data[offset + 1], size = (data[offset + 2] << 8) | data[offset + 3];
            int value = offset + 4;
            if (value + size > data.Length) break;
            if (size >= 8 && data[value + 1] == 0x01)
            {
                byte[] ip = data.AsSpan(value + 4, 4).ToArray();
                if (type == 0x0020)
                {
                    byte[] cookie = [0x21, 0x12, 0xA4, 0x42];
                    for (int i = 0; i < 4; i++) ip[i] ^= cookie[i];
                    return new IPAddress(ip);
                }
                if (type == 0x0001) mapped ??= new IPAddress(ip);
            }
            offset = value + ((size + 3) & ~3);
        }
        return mapped;
    }
}
