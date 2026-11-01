using System.Net;
using System.Net.Sockets;
using System.Text;
using Xunit;

namespace AntiRevival.Launcher.Tests;

/// <summary>
/// The host launcher's local endpoints with real sockets: an ordinary connection reaches the usual server address; a
/// connection the route assigns to the same-PC guest reaches the same-PC listener (127.0.0.2) from the guest's own source
/// (127.0.0.3), which is what gives the second game its own player on the server. The owner lookup names the process
/// that made a connection. Test ports are outside FIFA's.
/// </summary>
public sealed class SamePcRoutingTests
{
    private static readonly IPAddress SameServer = IPAddress.Parse("127.0.0.2"), SameSource = IPAddress.Parse("127.0.0.3");

    private static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    /// <summary>A listener on <paramref name="address"/>:<paramref name="port"/> that reports the peer of its first connection.</summary>
    private static async Task<IPEndPoint> PeerOfFirstConnectionAsync(TcpListener listener)
    {
        using var accepted = await listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(10));
        return (IPEndPoint)accepted.Client.RemoteEndPoint!;
    }

    [Fact]
    public async Task WithoutARouteConnectionsGoToTheUsualServer()
    {
        int port = FreePort();
        var server = new TcpListener(IPAddress.Parse("127.0.0.4"), port);
        server.Start();
        using var forwarder = new PortForwarder("127.0.0.4");
        forwarder.Start([port], [], skipIfLocalAlreadyServes: false);
        Task<IPEndPoint> peer = PeerOfFirstConnectionAsync(server);
        using var game = new TcpClient();
        await game.ConnectAsync(IPAddress.Loopback, port);
        Assert.NotEqual(SameSource, (await peer).Address);
        server.Stop();
    }

    [Fact]
    public async Task TheSamePcGuestRouteReachesTheSamePcListenerFromItsOwnSource()
    {
        int port = FreePort();
        var usual = new TcpListener(IPAddress.Parse("127.0.0.4"), port);
        var samePc = new TcpListener(SameServer, port);
        usual.Start();
        samePc.Start();
        int ownPid = Environment.ProcessId, ownerSeen = 0;
        using var forwarder = new PortForwarder("127.0.0.4")
        {
            // The real host route: the owner of the local connection decides.
            Route = (client, p, udp) =>
            {
                ownerSeen = LocalConnections.TcpOwner(client, new IPEndPoint(IPAddress.Loopback, p));
                return ownerSeen == ownPid ? (SameServer, SameSource) : null;
            },
        };
        forwarder.Start([port], [], skipIfLocalAlreadyServes: false);
        Task<IPEndPoint> peer = PeerOfFirstConnectionAsync(samePc);
        using var game = new TcpClient();
        await game.ConnectAsync(IPAddress.Loopback, port);
        IPEndPoint seen = await peer;
        Assert.Equal(ownPid, ownerSeen);
        Assert.Equal(SameSource, seen.Address);
        usual.Stop();
        samePc.Stop();
    }

    [Fact]
    public async Task UdpIsRoutedPerGameToo()
    {
        int port = FreePort();
        using var samePc = new UdpClient(new IPEndPoint(SameServer, port));
        int ownPid = Environment.ProcessId, ownerSeen = 0;
        using var forwarder = new PortForwarder("127.0.0.4")
        {
            Route = (client, p, udp) =>
            {
                ownerSeen = udp ? LocalConnections.UdpOwner(client) : 0;
                return ownerSeen == ownPid ? (SameServer, SameSource) : null;
            },
        };
        forwarder.Start([], [port], skipIfLocalAlreadyServes: false);
        using var game = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        await game.SendAsync(Encoding.ASCII.GetBytes("qos"), new IPEndPoint(IPAddress.Loopback, port));
        UdpReceiveResult received = await samePc.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(ownPid, ownerSeen);
        Assert.Equal(SameSource, received.RemoteEndPoint.Address);
        // The reply goes back to the game through the forwarder.
        await samePc.SendAsync(Encoding.ASCII.GetBytes("ok"), received.RemoteEndPoint);
        UdpReceiveResult reply = await game.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("ok", Encoding.ASCII.GetString(reply.Buffer));
    }

    [Fact]
    public async Task OwnerLookupNamesTheConnectingProcessAndSeesItsConnections()
    {
        var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var endpoint = (IPEndPoint)server.LocalEndpoint;
        using var client = new TcpClient();
        await client.ConnectAsync(endpoint.Address, endpoint.Port);
        Assert.Equal(Environment.ProcessId, LocalConnections.TcpOwner((IPEndPoint)client.Client.LocalEndPoint!, endpoint));
        Assert.True(LocalConnections.Reached(Environment.ProcessId, endpoint.Port));
        Assert.False(LocalConnections.Reached(Environment.ProcessId, 1));
        server.Stop();
    }
}
