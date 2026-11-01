using System.Net;
using Xunit;

namespace AntiRevival.Launcher.Tests;

/// <summary>Router / NAT classification for LAN hosting and the VPN-tunnel check for ZeroTier (no network access).</summary>
public sealed class NetworkDiagnosisTests
{
    private static IPAddress P(string text) => IPAddress.Parse(text);

    [Fact]
    public void NoUpnpRouterAsksToTurnUpnpOn()
    {
        NatReport r = NatDiagnosis.Classify(null, null, "", P("85.1.2.3"));
        Assert.Equal(NatVerdict.NoUpnp, r.Verdict);
        Assert.False(r.TryMapping);
        Assert.Contains("turn on UPnP", r.Message);
    }

    [Fact]
    public void RouterProblemsShowNumberedFixStepsWithTheRouterPageAndPorts()
    {
        NatReport r = NatDiagnosis.Classify(null, null, "", null, P("10.0.0.1"), "10.0.0.157", "TCP 44322, UDP 17502 and UDP 31000-31019");
        Assert.Contains("\nHow to fix:\n1. Open http://10.0.0.1 in a browser", r.Message);
        Assert.Contains("\n3. Press Host & Play again.", r.Message);
        Assert.Contains("forward TCP 44322, UDP 17502 and UDP 31000-31019 to this PC (10.0.0.157)", r.Message);
        string manual = NatDiagnosis.ManualForwarding("Router refused TCP 44322.", null, "192.168.1.5", "TCP 44322");
        Assert.StartsWith("Router refused TCP 44322.\nHow to fix:\n1. Open your router's page", manual);
        Assert.Contains("\nHow to fix:\n1. Find the provider's modem", NatDiagnosis.Classify("r", P("192.168.0.5"), "", null).Message);
    }

    [Theory]
    [InlineData("100.70.3.4", "CarrierGradeNat")]
    [InlineData("192.168.0.5", "DoubleNat")]
    [InlineData("10.1.1.1", "DoubleNat")]
    public void PrivateOrSharedRouterAddressCannotBeForwarded(string wan, string verdict)
    {
        NatReport r = NatDiagnosis.Classify("HT-360AX-V2", P(wan), "", P("85.1.2.3"));
        Assert.Equal(verdict, r.Verdict.ToString());
        Assert.False(r.TryMapping);
    }

    [Fact]
    public void PublicRouterAddressThatTheInternetDoesNotSeeIsUpstreamNat()
    {
        NatReport r = NatDiagnosis.Classify("router", P("85.1.2.3"), "", P("85.9.9.9"));
        Assert.Equal(NatVerdict.UpstreamNat, r.Verdict);
        Assert.False(r.TryMapping);
    }

    [Fact]
    public void ConfirmedPublicAddressIsOpenAndAdvertised()
    {
        NatReport r = NatDiagnosis.Classify("Mediatek", P("154.236.96.117"), "", P("154.236.96.117"));
        Assert.Equal(NatVerdict.Open, r.Verdict);
        Assert.True(r.TryMapping);
        Assert.Equal(P("154.236.96.117"), r.Advertise);
    }

    [Fact]
    public void RouterThatHidesItsAddressShowsItsOwnAnswer()
    {
        NatReport r = NatDiagnosis.Classify("HT-360AX-V2", null, "WANIPConnection (status Disconnected) answered an empty internet address", P("85.1.2.3"));
        Assert.Equal(NatVerdict.WanUnknown, r.Verdict);
        Assert.Contains("Disconnected", r.Message);
        Assert.True(r.TryMapping);
        Assert.False(NatDiagnosis.Classify("HT-360AX-V2", null, "", null).TryMapping);
    }

    [Fact]
    public void StunXorMappedAddressIsParsedForItsOwnTransactionOnly()
    {
        byte[] tx = Enumerable.Range(1, 12).Select(i => (byte)i).ToArray();
        byte[] ip = [85 ^ 0x21, 1 ^ 0x12, 2 ^ 0xA4, 3 ^ 0x42];
        byte[] response = new byte[] { 1, 1, 0, 12, 0x21, 0x12, 0xA4, 0x42 }.Concat(tx).Concat(new byte[] { 0, 0x20, 0, 8, 0, 1, 0, 0 }).Concat(ip).ToArray();
        Assert.Equal("85.1.2.3", NatDiagnosis.ParseBindingResponse(response, tx)?.ToString());
        Assert.Null(NatDiagnosis.ParseBindingResponse(response, new byte[12]));
    }

    [Theory]
    [InlineData("nekoray-tun", "sing-tun Tunnel", true)]
    [InlineData("Project21", "WireGuard Tunnel", true)]
    [InlineData("Ethernet 3", "TAP-Windows Adapter V9", true)]
    [InlineData("ZeroTier One [f3797ba7a8866cc8]", "ZeroTier Virtual Port", false)]
    [InlineData("Ethernet", "Realtek PCIe GbE Family Controller", false)]
    [InlineData("Wi-Fi", "Intel(R) Wi-Fi 6 AX201 160MHz", false)]
    [InlineData("Ethernet", "Fortune Networks Adapter", false)]
    public void TunnelAdaptersAreRecognised(string name, string description, bool tunnel) =>
        Assert.Equal(tunnel, NetworkPath.IsTunnelAdapter(name, description));

    [Fact]
    public void OnlyTimeoutsMeanNothingAnswered()
    {
        Assert.True(NetworkPath.NothingAnswered(["OperationCanceledException: The operation was canceled.", "TaskCanceledException: HttpClient.Timeout of 15 seconds"]));
        Assert.False(NetworkPath.NothingAnswered(["SocketException: actively refused"]));
        Assert.False(NetworkPath.NothingAnswered([]));
    }

    [Fact]
    public void PointToPointTunnelAddressesAreNotLanSubnets()
    {
        var lan = new HostAddressOption("10.0.0.12", 24, "Ethernet");
        Assert.True(lan.Contains("10.0.0.138"));
        Assert.False(lan.Contains("10.203.22.146"));
    }

    /// <summary>ZeroTier beside a VPN tunnel (owner, 2026-10-18): bound to the physical address, the user's own settings kept.</summary>
    [Fact]
    public void ZeroTierIsBoundToThePhysicalAddressAndUnboundAgainWithoutTouchingTheRest()
    {
        static System.Text.Json.Nodes.JsonObject J(string text) => (System.Text.Json.Nodes.JsonObject)System.Text.Json.Nodes.JsonNode.Parse(text)!;
        // No file yet: bind.
        var bound = J(NetworkPath.UpdatedLocalConf(null, "192.168.1.6")!);
        Assert.Equal("192.168.1.6", bound["settings"]!["bind"]![0]!.GetValue<string>());
        // Same address again: nothing to do (no admin prompt, no restart). A new DHCP address: rebound.
        Assert.Null(NetworkPath.UpdatedLocalConf(bound.ToJsonString(), "192.168.1.6"));
        Assert.Equal("192.168.1.9", J(NetworkPath.UpdatedLocalConf(bound.ToJsonString(), "192.168.1.9")!)["settings"]!["bind"]![0]!.GetValue<string>());
        // The user's other settings stay; the user's own binding is never replaced or removed.
        var mine = """{"settings":{"primaryPort":9993,"portMappingEnabled":false}}""";
        var kept = J(NetworkPath.UpdatedLocalConf(mine, "192.168.1.6")!);
        Assert.Equal(9993, kept["settings"]!["primaryPort"]!.GetValue<int>());
        Assert.Null(NetworkPath.UpdatedLocalConf("""{"settings":{"bind":["10.0.0.5"]}}""", "192.168.1.6"));
        Assert.Null(NetworkPath.UpdatedLocalConf("""{"settings":{"bind":["10.0.0.5"]}}""", null));
        // VPN off: only Anti Revival's binding goes.
        var unbound = J(NetworkPath.UpdatedLocalConf(kept.ToJsonString(), null)!);
        Assert.Null(unbound["settings"]!["bind"]);
        Assert.Equal(9993, unbound["settings"]!["primaryPort"]!.GetValue<int>());
        Assert.Null(NetworkPath.UpdatedLocalConf(unbound.ToJsonString(), null));
        Assert.Null(NetworkPath.UpdatedLocalConf("not json", "192.168.1.6"));
    }
}
