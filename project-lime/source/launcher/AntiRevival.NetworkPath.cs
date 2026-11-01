using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace AntiRevival.Launcher;

/// <summary>
/// Read-only checks of the path ZeroTier itself needs. ZeroTier carries the FIFA traffic inside its own UDP connection
/// (port 9993) between the two PCs' internet addresses. When a VPN or proxy tunnel (NekoRay / sing-box / v2ray / Clash TUN
/// mode, WireGuard or OpenVPN full tunnel…) owns this PC's default route, that UDP goes into the tunnel and the two PCs
/// usually cannot reach each other at all, even though both show a ZeroTier address. KeepZeroTierOutsideTunnelAsync binds
/// ZeroTier to the physical adapter so it bypasses such a tunnel; nothing here changes routes or adapters.
/// </summary>
internal static class NetworkPath
{
    private static readonly string[] TunnelMarkers =
        ["nekoray", "sing-box", "singbox", "v2ray", "xray", "clash", "hiddify", "outline", "wintun", "wireguard", "openvpn",
         "tap-windows", "tap-win32", "tun", "vpn", "proton", "nordlynx", "warp", "cloudflare"];

    /// <summary>True for a VPN/proxy tunnel adapter (never ZeroTier itself).</summary>
    public static bool IsTunnelAdapter(string name, string description)
    {
        string text = (name + " " + description).ToLowerInvariant();
        if (text.Contains("zerotier")) return false;
        return TunnelMarkers.Any(marker => marker == "tun"
            ? System.Text.RegularExpressions.Regex.IsMatch(text, @"(^|[^a-z])tun([^a-z]|$)")
            : text.Contains(marker));
    }

    /// <summary>The message for a tunnel adapter that carries this PC's internet traffic, or null when there is none.</summary>
    public static string? DescribeBlocker(string? adapterName, string? adapterDescription) =>
        adapterName is null || !IsTunnelAdapter(adapterName, adapterDescription ?? "") ? null :
        $"This PC's internet traffic goes through \"{adapterName}\" (a VPN or proxy tunnel). ZeroTier's own connection to the " +
        "other PC (UDP 9993) is sent into that tunnel and usually cannot get through, so the PCs cannot reach each other even " +
        "though both have ZeroTier addresses. Turn off that VPN/proxy (or its TUN / \"system proxy for all apps\" mode), " +
        "then restart ZeroTier One (or sign out and back in) and try again.";

    /// <summary>The adapter Windows would use to reach the internet (route lookup only; nothing is sent).</summary>
    public static (string Name, string Description)? DefaultRouteAdapter()
    {
        try
        {
            uint destination = BitConverter.ToUInt32(IPAddress.Parse("8.8.8.8").GetAddressBytes(), 0);
            if (GetBestInterface(destination, out uint index) != 0) return null;
            foreach (NetworkInterface adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                IPv4InterfaceProperties? v4 = null;
                try { v4 = adapter.GetIPProperties().GetIPv4Properties(); } catch (NetworkInformationException) { }
                if (v4 is not null && v4.Index == index) return (adapter.Name, adapter.Description);
            }
        }
        catch (Exception error) when (error is NetworkInformationException or SocketException or DllNotFoundException or EntryPointNotFoundException) { }
        return null;
    }

    /// <summary>Why ZeroTier is unlikely to connect from this PC, or null when nothing is in the way.</summary>
    public static string? ZeroTierBlocker() => DefaultRouteAdapter() is { } adapter ? DescribeBlocker(adapter.Name, adapter.Description) : null;

    /// <summary>True when every failed check failed by timing out: nothing answered at all, so the network path is broken
    /// (rather than a service refusing or answering wrongly).</summary>
    public static bool NothingAnswered(IEnumerable<string> failureDetails)
    {
        var details = failureDetails.ToList();
        return details.Count > 0 && details.All(detail =>
            detail.Contains("OperationCanceledException", StringComparison.Ordinal) || detail.Contains("TaskCanceledException", StringComparison.Ordinal) ||
            detail.Contains("timed out", StringComparison.OrdinalIgnoreCase) || detail.Contains("Timeout", StringComparison.Ordinal));
    }

    /// <summary>The guest-side explanation when a ZeroTier host address answered nothing.</summary>
    public static string ZeroTierUnreachable(string hostAddress, string? localBlocker) =>
        $"{hostAddress} did not answer at all over ZeroTier (every FIFA 21 service timed out), so the ZeroTier link between the " +
        "two PCs is not carrying traffic. " + (localBlocker is not null ? localBlocker + " " : "") +
        "Check on BOTH PCs: ZeroTier One is running and the network shows OK with an address; both PCs are authorized in " +
        "ZeroTier Central; no VPN or proxy tunnel (NekoRay, v2ray, Clash, WireGuard, OpenVPN…) is on; the host's launcher " +
        "shows Firewall OK. Then, in an administrator Command Prompt, `zerotier-cli peers` should list the other PC as DIRECT.";

    public const string ZeroTierLocalConf = @"C:\ProgramData\ZeroTier\One\local.conf";
    private const string BindMarker = "antiRevivalBind";

    /// <summary>The physical adapter's IPv4 (Ethernet / Wi-Fi with a gateway; no tunnel, ZeroTier or link-local address).</summary>
    public static string? PhysicalAddress()
    {
        foreach (NetworkInterface adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != OperationalStatus.Up || adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                IsTunnelAdapter(adapter.Name, adapter.Description) || (adapter.Name + adapter.Description).Contains("ZeroTier", StringComparison.OrdinalIgnoreCase)) continue;
            IPInterfaceProperties properties = adapter.GetIPProperties();
            if (!properties.GatewayAddresses.Any(gateway => gateway.Address.AddressFamily == AddressFamily.InterNetwork && !gateway.Address.Equals(IPAddress.Any))) continue;
            if (properties.UnicastAddresses.FirstOrDefault(unicast => unicast.Address.AddressFamily == AddressFamily.InterNetwork &&
                    !unicast.Address.ToString().StartsWith("169.254.", StringComparison.Ordinal)) is { } address)
                return address.Address.ToString();
        }
        return null;
    }

    /// <summary>
    /// local.conf with ZeroTier bound to <paramref name="bindAddress"/> (null: Anti Revival's binding removed), or null when
    /// nothing changes. Everything else in the file is kept, and only a binding Anti Revival made (its marker) is removed.
    /// </summary>
    public static string? UpdatedLocalConf(string? existing, string? bindAddress)
    {
        System.Text.Json.Nodes.JsonObject conf;
        try { conf = System.Text.Json.Nodes.JsonNode.Parse(string.IsNullOrWhiteSpace(existing) ? "{}" : existing) as System.Text.Json.Nodes.JsonObject ?? new(); }
        catch (System.Text.Json.JsonException) { return null; }   // a file we cannot read safely is left alone
        string? ours = conf[BindMarker]?.GetValue<string>();
        var settings = conf["settings"] as System.Text.Json.Nodes.JsonObject;
        string? bound = settings?["bind"] is System.Text.Json.Nodes.JsonArray { Count: 1 } one ? one[0]?.GetValue<string>() : null;
        if (bindAddress is not null)
        {
            if (ours == bindAddress && bound == bindAddress) return null;
            if (settings?["bind"] is not null && ours is null) return null;   // the user's own binding wins
            if (settings is null) conf["settings"] = settings = new System.Text.Json.Nodes.JsonObject();
            settings["bind"] = new System.Text.Json.Nodes.JsonArray(bindAddress);
            conf[BindMarker] = bindAddress;
        }
        else
        {
            if (ours is null) return null;
            if (bound == ours) settings!.Remove("bind");
            conf.Remove(BindMarker);
        }
        return conf.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
    }

    /// <summary>
    /// Keeps ZeroTier working while a VPN/proxy tunnel (NekoRay TUN …) owns the default route: ZeroTier is bound to the
    /// physical adapter's address, and Windows sends a packet from that address only through that adapter, so ZeroTier's
    /// UDP 9993 goes straight to the internet while everything else stays in the VPN (checked 2026-10-18: STUN saw the ISP
    /// address bound, the VPN address unbound). Without a tunnel the binding is removed again. Null: nothing to do.
    /// Owner, 2026-10-18: ZeroTier through the VPN (build 10) lost ~50% of its packets and clubs would not load; restored.
    /// </summary>
    public static async Task<(bool Ok, string Detail)?> KeepZeroTierOutsideTunnelAsync()
    {
        (string Name, string Description)? route = DefaultRouteAdapter();
        bool tunnel = route is { } r && IsTunnelAdapter(r.Name, r.Description);
        string? physical = tunnel ? PhysicalAddress() : null;
        if (tunnel && physical is null) return (false, DescribeBlocker(route!.Value.Name, route.Value.Description)!);
        string? existing;
        try { existing = File.Exists(ZeroTierLocalConf) ? File.ReadAllText(ZeroTierLocalConf) : null; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return tunnel ? (false, DescribeBlocker(route!.Value.Name, route.Value.Description)!) : null; }
        string? updated = UpdatedLocalConf(existing, physical);
        if (updated is null)
            return tunnel ? (existing?.Contains(physical!, StringComparison.Ordinal) == true
                ? (true, $"ZeroTier sends from {physical} directly, outside \"{route!.Value.Name}\"; the VPN stays on for everything else.")
                : (false, DescribeBlocker(route!.Value.Name, route.Value.Description)!)) : null;
        string content = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(updated));
        int code = await PowerShell.RunElevatedAsync(
            $"$f='{ZeroTierLocalConf}'; if ((Test-Path $f) -and -not (Test-Path ($f + '.antirevival-backup'))) {{ Copy-Item $f ($f + '.antirevival-backup') }}; " +
            $"[IO.File]::WriteAllText($f, [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('{content}'))); " +
            "Restart-Service ZeroTierOneService -Force -ErrorAction Stop; exit 0");
        if (code != 0)
            return (false, code == 1223 ? "Windows administrator approval was declined, so ZeroTier still sends into the VPN tunnel. " + DescribeBlocker(route?.Name, route?.Description)
                                        : $"ZeroTier could not be set to bypass the VPN tunnel (code {code}).");
        // ZeroTier needs a few seconds after its restart before its adapter carries traffic again.
        for (int i = 0; i < 30 && !NetworkInterface.GetAllNetworkInterfaces().Any(a => a.OperationalStatus == OperationalStatus.Up && a.Description.Contains("ZeroTier", StringComparison.OrdinalIgnoreCase)); i++)
            await Task.Delay(1000);
        await Task.Delay(5000);
        return tunnel ? (true, $"ZeroTier now sends from {physical} directly, outside \"{route!.Value.Name}\"; the VPN stays on for everything else.") : null;
    }

    /// <summary>The adapter Windows uses to reach <paramref name="address"/> (route lookup only).</summary>
    public static (string Name, string Description, int Index)? RouteAdapter(string address)
    {
        try
        {
            if (GetBestInterface(BitConverter.ToUInt32(IPAddress.Parse(address).GetAddressBytes(), 0), out uint index) != 0) return null;
            foreach (NetworkInterface adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                IPv4InterfaceProperties? v4 = null;
                try { v4 = adapter.GetIPProperties().GetIPv4Properties(); } catch (NetworkInformationException) { }
                if (v4 is not null && v4.Index == index) return (adapter.Name, adapter.Description, (int)index);
            }
        }
        catch (Exception error) when (error is NetworkInformationException or SocketException or FormatException or DllNotFoundException or EntryPointNotFoundException) { }
        return null;
    }

    /// <summary>The physical adapter (Ethernet / Wi-Fi) with its IPv4 gateway and interface index, or null.</summary>
    public static (string Name, int Index, string Gateway)? PhysicalGateway()
    {
        foreach (NetworkInterface adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != OperationalStatus.Up || adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                IsTunnelAdapter(adapter.Name, adapter.Description) || (adapter.Name + adapter.Description).Contains("ZeroTier", StringComparison.OrdinalIgnoreCase)) continue;
            IPInterfaceProperties properties = adapter.GetIPProperties();
            if (properties.GatewayAddresses.FirstOrDefault(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)) is not { } gateway) continue;
            IPv4InterfaceProperties? v4 = null;
            try { v4 = properties.GetIPv4Properties(); } catch (NetworkInformationException) { }
            if (v4 is not null) return (adapter.Name, v4.Index, gateway.Address.ToString());
        }
        return null;
    }

    /// <summary>
    /// VPS launcher: when a VPN/proxy tunnel (NekoRay TUN …) carries the route to the Anti Revival server, every game packet
    /// takes the proxy's detour (measured 2026-11-01: 665 ms UDP median, 2.5 s per FUT request, against 88 ms / 0.18 s
    /// direct). A host route sends only the server's address through the physical adapter; the VPN stays on for everything
    /// else. Not persistent: Windows drops it at restart. Null when nothing is in the way.
    /// </summary>
    public static async Task<(bool Ok, string Detail)?> KeepServerOutsideTunnelAsync(string server)
    {
        if (RouteAdapter(server) is not { } route || !IsTunnelAdapter(route.Name, route.Description)) return null;
        if (PhysicalGateway() is not { } physical)
            return (false, $"The server is reached through \"{route.Name}\" (a VPN or proxy) and no direct network adapter was found. Turn the VPN off for the best connection.");
        int code = await PowerShell.RunElevatedAsync(
            $"route delete {server} | Out-Null; route add {server} mask 255.255.255.255 {physical.Gateway} metric 1 if {physical.Index} | Out-Null; exit $LASTEXITCODE");
        if (code != 0)
            return (false, code == 1223 ? $"Windows approval was declined, so the game still goes through \"{route.Name}\" (slow). Turn the VPN off, or press Play again and approve."
                                        : $"The direct route to the server could not be added (code {code}); the game goes through \"{route.Name}\" (slow).");
        return RouteAdapter(server) is { } now && !IsTunnelAdapter(now.Name, now.Description)
            ? (true, $"the server ({server}) is reached directly through \"{physical.Name}\"; \"{route.Name}\" stays on for everything else")
            : (false, $"The direct route was added but Windows still sends to {server} through \"{route.Name}\". Turn the VPN off for the best connection.");
    }

    [DllImport("iphlpapi.dll")]
    private static extern int GetBestInterface(uint destAddr, out uint bestIfIndex);
}
