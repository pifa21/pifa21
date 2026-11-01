using System.Net;
using Aurora21.UltimateTeam.Server.Hosting;
using Aurora21.UltimateTeam.Server.Relay;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Aurora21.UltimateTeam.Tests.Protocol;

/// <summary>
/// Which gameplay address each player is given. A home host whose router forwards the ports advertises its public address;
/// peers on the host's subnet use the LAN address unless the peer is the router gateway (a NAT hairpin source). A private
/// advertised address (VPN / overlay deployments) stays the address for everyone.
/// </summary>
public sealed class GameplayRelayAdvertisedTests
{
    private static RelayAllocation Allocate(string? advertised, int port, params RelayPlayer[] players)
    {
        var networkInfo = new GameplayRelayNetworkInfo(IPAddress.Parse("255.255.255.0"), new[] { IPAddress.Parse("192.168.1.1") });
        return Allocate(advertised, port, networkInfo, players);
    }

    private static RelayAllocation Allocate(string? advertised, int port, GameplayRelayNetworkInfo networkInfo, params RelayPlayer[] players)
    {
        var relay = new GameplayRelay(
            new GameplayRelayOptions { Enabled = true, BindAddress = "127.0.0.1", AdvertisedAddress = advertised, PortStart = port, PortEnd = port + 1 },
            NullLogger.Instance, null, _ => networkInfo);
        relay.Start("127.0.0.1");
        try { return relay.Allocate(1, players)!; }
        finally { relay.Dispose(); }
    }

    [Fact]
    public void PublicHostGivesLanPlayersTheLanAddressAndInternetPlayersThePublicOne()
    {
        var allocation = Allocate("203.0.113.7", 47210,
            new RelayPlayer("lan", "192.168.1.30", "192.168.1.20"),
            new RelayPlayer("internet", "198.51.100.44", "192.168.1.20"));
        Assert.Equal("192.168.1.20", allocation.Advertised["lan"]);
        Assert.Equal("203.0.113.7", allocation.Advertised["internet"]);
    }

    [Fact]
    public void PublicHostGivesTheHostsOwnGameTheLanAddress()
    {
        // The host's game reaches its own server through the launcher's forwarder, from the host's LAN address.
        var allocation = Allocate("203.0.113.7", 47212,
            new RelayPlayer("host", "192.168.1.20", "192.168.1.20"),
            new RelayPlayer("internet", "198.51.100.44", "192.168.1.20"));
        Assert.Equal("192.168.1.20", allocation.Advertised["host"]);
        Assert.Equal("203.0.113.7", allocation.Advertised["internet"]);
    }

    [Fact]
    public void PublicHostGivesRouterHairpinPeersThePublicAddress()
    {
        // The router rewrites a client connecting through the public host address to the gateway IP. The peer is
        // numerically on the server's subnet, but its relay packets must use the public port-forwarded address.
        var networkInfo = new GameplayRelayNetworkInfo(IPAddress.Parse("255.255.255.0"), new[] { IPAddress.Parse("10.0.0.138") });
        var allocation = Allocate("203.0.113.7", 47218, networkInfo,
            new RelayPlayer("hairpin", "10.0.0.138", "10.0.0.12"),
            new RelayPlayer("host", "10.0.0.12", "10.0.0.12"));
        Assert.Equal("203.0.113.7", allocation.Advertised["hairpin"]);
        Assert.Equal("10.0.0.12", allocation.Advertised["host"]);
    }

    [Fact]
    public void PublicHostGivesPrivatePeersOutsideItsSubnetThePublicAddress()
    {
        var allocation = Allocate("203.0.113.7", 47220,
            new RelayPlayer("remote-private", "10.0.0.138", "192.168.1.20"),
            new RelayPlayer("host", "192.168.1.20", "192.168.1.20"));
        Assert.Equal("203.0.113.7", allocation.Advertised["remote-private"]);
        Assert.Equal("192.168.1.20", allocation.Advertised["host"]);
    }

    [Fact]
    public void CarrierGradeNatPeerIsNotTreatedAsInternet()
    {
        Assert.False(GameplayRelay.IsPublicIpv4("100.72.1.5"));
        Assert.False(GameplayRelay.IsPublicIpv4("172.20.0.4"));
        Assert.False(GameplayRelay.IsPublicIpv4("169.254.3.3"));
        Assert.True(GameplayRelay.IsPublicIpv4("203.0.113.7"));
        Assert.True(GameplayRelay.IsPublicIpv4("172.32.0.1"));
    }

    [Fact]
    public void PrivateAdvertisedAddressIsUsedForEveryone()
    {
        var allocation = Allocate("10.203.21.1", 47214,
            new RelayPlayer("a", "10.203.20.5", "10.203.21.1"),
            new RelayPlayer("b", "10.203.20.6", "10.203.21.1"));
        Assert.Equal("10.203.21.1", allocation.Advertised["a"]);
        Assert.Equal("10.203.21.1", allocation.Advertised["b"]);
    }

    [Fact]
    public void NoAdvertisedAddressKeepsTheAutomaticChoice()
    {
        var allocation = Allocate(null, 47216,
            new RelayPlayer("a", "192.168.1.30", "192.168.1.20"),
            new RelayPlayer("b", "192.168.1.31", "192.168.1.20"));
        Assert.Equal("192.168.1.20", allocation.Advertised["a"]);
    }
}
