using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace AntiRevival.Launcher;

/// <summary>
/// UPnP Internet Gateway Device client: finds the home router, reads its public (WAN) address and
/// forwards the host's ports to this PC. It talks only to the router on the local network; no
/// outside service is used. Routers with UPnP switched off, or behind carrier-grade NAT, are reported.
/// </summary>
internal sealed class UpnpGateway
{
    // A router can expose several WAN connection services (for example an unused WANIPConnection next to the PPPoE
    // WANPPPConnection that is actually online); only one of them has the internet address and accepts mappings.
    private readonly IReadOnlyList<(string Url, string Type)> services;
    private string controlUrl;
    private string serviceType;
    public IPAddress LocalAddress { get; }
    public string RouterName { get; }

    private UpnpGateway(IReadOnlyList<(string Url, string Type)> services, IPAddress localAddress, string routerName)
    {
        this.services = services;
        (controlUrl, serviceType) = services[0];
        LocalAddress = localAddress;
        RouterName = routerName;
    }

    public sealed record Mapping(string Protocol, int Port);

    /// <summary>What the router said about its internet (WAN) side: the address, and the router's own answers when there is none.</summary>
    public sealed record WanReport(IPAddress? Address, string Detail);

    /// <summary>
    /// Reads the WAN address from every WAN connection service the router lists and keeps the one that is online
    /// (a public address first, then any address). The router's exact answers are kept, so "no public address" can be
    /// told apart from "UPnP control refused", "WAN disconnected" or "the router answered an empty address".
    /// </summary>
    public async Task<WanReport> ReadWanAsync()
    {
        var notes = new List<string>();
        (string Url, string Type, IPAddress Address)? privateWan = null;
        foreach ((string url, string type) in services)
        {
            (controlUrl, serviceType) = (url, type);
            string kind = type.Contains("WANPPPConnection", StringComparison.Ordinal) ? "WANPPPConnection" : "WANIPConnection";
            string status = "";
            try { status = Regex.Match(await SoapAsync("GetStatusInfo", ""), "<NewConnectionStatus>([^<]*)</NewConnectionStatus>").Groups[1].Value.Trim(); }
            catch (Exception error) when (error is InvalidOperationException or HttpRequestException or TaskCanceledException) { }
            try
            {
                IPAddress? address = await GetExternalAddressAsync();
                if (address is null || address.Equals(IPAddress.Any))
                {
                    notes.Add($"{kind}{(status.Length > 0 ? $" (status {status})" : "")} answered an empty internet address");
                    continue;
                }
                if (!IsNonPublic(address)) return new WanReport(address, $"{kind} {address}{(status.Length > 0 ? $" ({status})" : "")}");
                privateWan ??= (url, type, address);
                notes.Add($"{kind} {address}");
            }
            catch (Exception error) when (error is InvalidOperationException or HttpRequestException or TaskCanceledException)
            {
                notes.Add($"{kind}: {error.Message}");
            }
        }
        if (privateWan is { } wan)
        {
            (controlUrl, serviceType) = (wan.Url, wan.Type);
            return new WanReport(wan.Address, string.Join("; ", notes));
        }
        (controlUrl, serviceType) = services[0];
        return new WanReport(null, string.Join("; ", notes));
    }

    /// <param name="lanAddress">The LAN address to search from. Without it Windows may send the search out of a VPN/tunnel
    /// or virtual adapter (the default route), and the router never sees it.</param>
    public static async Task<UpnpGateway?> DiscoverAsync(TimeSpan timeout, IPAddress? lanAddress = null)
    {
        using var udp = lanAddress is null ? new UdpClient(AddressFamily.InterNetwork) : new UdpClient(new IPEndPoint(lanAddress, 0));
        if (lanAddress is not null) udp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, lanAddress.GetAddressBytes());
        var multicast = new IPEndPoint(IPAddress.Parse("239.255.255.250"), 1900);
        // IGD version 2 routers do not all answer a version 1 search, so ask for both.
        foreach (string target in new[] { "urn:schemas-upnp-org:device:InternetGatewayDevice:1", "urn:schemas-upnp-org:device:InternetGatewayDevice:2" })
        {
            byte[] request = Encoding.ASCII.GetBytes("M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nMAN: \"ssdp:discover\"\r\nMX: 2\r\n" +
                                                     $"ST: {target}\r\n\r\n");
            for (int i = 0; i < 2; i++) await udp.SendAsync(request, multicast);
        }
        using var limit = new CancellationTokenSource(timeout);
        var seen = new HashSet<string>();
        while (!limit.IsCancellationRequested)
        {
            UdpReceiveResult reply;
            try { reply = await udp.ReceiveAsync(limit.Token); }
            catch (OperationCanceledException) { break; }
            Match location = Regex.Match(Encoding.ASCII.GetString(reply.Buffer), @"(?im)^location:\s*(\S+)");
            if (!location.Success || !seen.Add(location.Groups[1].Value)) continue;
            try
            {
                UpnpGateway? gateway = await FromDescriptionAsync(new Uri(location.Groups[1].Value), reply.RemoteEndPoint.Address);
                if (gateway is not null) return gateway;
            }
            catch (Exception error) when (error is HttpRequestException or TaskCanceledException or System.Xml.XmlException or UriFormatException) { }
        }
        return null;
    }

    private static async Task<UpnpGateway?> FromDescriptionAsync(Uri location, IPAddress router)
    {
        using var handler = new HttpClientHandler { UseProxy = false };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(4) };
        XDocument description = XDocument.Parse(await http.GetStringAsync(location));
        XNamespace ns = description.Root!.Name.Namespace;
        string friendly = description.Descendants(ns + "friendlyName").FirstOrDefault()?.Value ?? router.ToString();
        var found = new List<(string Url, string Type)>();
        foreach (XElement service in description.Descendants(ns + "service"))
        {
            string type = service.Element(ns + "serviceType")?.Value ?? "";
            if (!type.StartsWith("urn:schemas-upnp-org:service:", StringComparison.Ordinal)) continue;   // not TR-064 variants
            if (!type.Contains("WANIPConnection", StringComparison.Ordinal) && !type.Contains("WANPPPConnection", StringComparison.Ordinal)) continue;
            string control = service.Element(ns + "controlURL")?.Value ?? "";
            if (control.Length == 0) continue;
            string baseUrl = description.Root.Element(ns + "URLBase")?.Value is { Length: > 0 } urlBase ? urlBase : location.GetLeftPart(UriPartial.Authority);
            found.Add((new Uri(new Uri(baseUrl), control).ToString(), type));
        }
        if (found.Count == 0) return null;
        // The LAN address this PC uses towards the router is the address the mapping must point at.
        using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        probe.Connect(router, 1900);
        return new UpnpGateway(found, ((IPEndPoint)probe.LocalEndPoint!).Address, friendly);
    }

    private async Task<string> SoapAsync(string action, string arguments)
    {
        string body = "<?xml version=\"1.0\"?><s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" " +
                      "s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\"><s:Body>" +
                      $"<u:{action} xmlns:u=\"{serviceType}\">{arguments}</u:{action}></s:Body></s:Envelope>";
        using var handler = new HttpClientHandler { UseProxy = false };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(6) };
        using var request = new HttpRequestMessage(HttpMethod.Post, controlUrl) { Content = new StringContent(body, Encoding.UTF8, "text/xml") };
        request.Headers.TryAddWithoutValidation("SOAPAction", $"\"{serviceType}#{action}\"");
        using HttpResponseMessage response = await http.SendAsync(request);
        string text = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
        {
            string code = Regex.Match(text, "<errorCode>(\\d+)</errorCode>").Groups[1].Value;
            string description = Regex.Match(text, "<errorDescription>([^<]*)</errorDescription>").Groups[1].Value;
            throw new InvalidOperationException($"router refused {action} (HTTP {(int)response.StatusCode}{(code.Length > 0 ? $", UPnP error {code} {description}" : "")})");
        }
        return text;
    }

    public async Task<IPAddress?> GetExternalAddressAsync()
    {
        string text = await SoapAsync("GetExternalIPAddress", "");
        string value = Regex.Match(text, "<NewExternalIPAddress>([^<]*)</NewExternalIPAddress>").Groups[1].Value.Trim();
        return IPAddress.TryParse(value, out IPAddress? address) && address.AddressFamily == AddressFamily.InterNetwork ? address : null;
    }

    public Task AddMappingAsync(Mapping mapping, string description) => SoapAsync("AddPortMapping",
        $"<NewRemoteHost></NewRemoteHost><NewExternalPort>{mapping.Port}</NewExternalPort><NewProtocol>{mapping.Protocol}</NewProtocol>" +
        $"<NewInternalPort>{mapping.Port}</NewInternalPort><NewInternalClient>{LocalAddress}</NewInternalClient><NewEnabled>1</NewEnabled>" +
        $"<NewPortMappingDescription>{description}</NewPortMappingDescription><NewLeaseDuration>0</NewLeaseDuration>");

    /// <summary>True when the router reports this exact mapping pointing at this PC.</summary>
    public async Task<bool> VerifyMappingAsync(Mapping mapping)
    {
        try
        {
            string text = await SoapAsync("GetSpecificPortMappingEntry",
                $"<NewRemoteHost></NewRemoteHost><NewExternalPort>{mapping.Port}</NewExternalPort><NewProtocol>{mapping.Protocol}</NewProtocol>");
            return Regex.Match(text, "<NewInternalClient>([^<]*)</NewInternalClient>").Groups[1].Value.Trim() == LocalAddress.ToString();
        }
        catch (Exception error) when (error is InvalidOperationException or HttpRequestException or TaskCanceledException) { return false; }
    }

    /// <summary>The internal client an existing mapping points at, or null when the port is free.</summary>
    public async Task<string?> ExistingMappingClientAsync(Mapping mapping)
    {
        try
        {
            string text = await SoapAsync("GetSpecificPortMappingEntry",
                $"<NewRemoteHost></NewRemoteHost><NewExternalPort>{mapping.Port}</NewExternalPort><NewProtocol>{mapping.Protocol}</NewProtocol>");
            return Regex.Match(text, "<NewInternalClient>([^<]*)</NewInternalClient>").Groups[1].Value.Trim();
        }
        catch (Exception error) when (error is InvalidOperationException or HttpRequestException or TaskCanceledException) { return null; }
    }

    /// <summary>
    /// Removes an Anti Revival mapping that points at another LAN address where no host answers any more (TCP
    /// <paramref name="hostTcpPort"/>): mappings never expire, so a session that ended in a crash leaves them pointing at
    /// the PC's old DHCP address and every later Host & Play was refused. Returns true when it was removed. Mappings made
    /// by other programs, or by a live host elsewhere on the LAN, are left alone.
    /// </summary>
    public async Task<bool> RemoveStaleMappingAsync(Mapping mapping, string client, int hostTcpPort)
    {
        string text;
        try
        {
            text = await SoapAsync("GetSpecificPortMappingEntry",
                $"<NewRemoteHost></NewRemoteHost><NewExternalPort>{mapping.Port}</NewExternalPort><NewProtocol>{mapping.Protocol}</NewProtocol>");
        }
        catch (Exception error) when (error is InvalidOperationException or HttpRequestException or TaskCanceledException) { return false; }
        if (!Regex.Match(text, "<NewPortMappingDescription>([^<]*)</NewPortMappingDescription>").Groups[1].Value.StartsWith("Anti Revival", StringComparison.Ordinal)) return false;
        if (!liveHosts.TryGetValue(client, out bool live)) liveHosts[client] = live = await AnswersAsync(client, hostTcpPort);
        if (live) return false;
        await DeleteMappingAsync(mapping);
        return true;
    }

    private readonly Dictionary<string, bool> liveHosts = new();

    private static async Task<bool> AnswersAsync(string address, int port)
    {
        using var tcp = new TcpClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { await tcp.ConnectAsync(IPAddress.Parse(address), port, timeout.Token); return true; }
        catch (Exception error) when (error is SocketException or OperationCanceledException or FormatException) { return false; }
    }

    public async Task DeleteMappingAsync(Mapping mapping)
    {
        try
        {
            await SoapAsync("DeletePortMapping",
                $"<NewRemoteHost></NewRemoteHost><NewExternalPort>{mapping.Port}</NewExternalPort><NewProtocol>{mapping.Protocol}</NewProtocol>");
        }
        catch (Exception error) when (error is InvalidOperationException or HttpRequestException or TaskCanceledException) { }
    }

    /// <summary>Public address that cannot receive inbound connections: private ranges or carrier-grade NAT (100.64.0.0/10).</summary>
    public static bool IsNonPublic(IPAddress address)
    {
        byte[] b = address.GetAddressBytes();
        return b[0] == 10 || b[0] == 127 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168)
               || (b[0] == 100 && b[1] is >= 64 and <= 127) || (b[0] == 169 && b[1] == 254) || b[0] == 0;
    }
}
