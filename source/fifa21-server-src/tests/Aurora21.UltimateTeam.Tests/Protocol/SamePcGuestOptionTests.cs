using System.Net;
using Aurora21.UltimateTeam.Server.Hosting;
using Xunit;

namespace Aurora21.UltimateTeam.Tests.Protocol;

/// <summary>
/// --same-pc-guest-address: the extra game listeners for a second FIFA 21 on the host's own PC are loopback only, never
/// 127.0.0.1 (the launcher's own endpoints live there), and only with peer-IP identity (the point is a second player).
/// </summary>
public sealed class SamePcGuestOptionTests
{
    private static ServeOptions Options(string? address, PlayerIdentityMode mode = PlayerIdentityMode.PeerIp) =>
        new("192.168.1.2", LsxMode.Off, null, false) { IdentityMode = mode, SamePcGuestAddress = address };

    [Fact]
    public void OffByDefault() => Assert.Null(ServeCommand.SamePcGuestBind(Options(null)));

    [Fact]
    public void ASecondLoopbackAddressIsAccepted() => Assert.Equal(IPAddress.Parse("127.0.0.2"), ServeCommand.SamePcGuestBind(Options("127.0.0.2")));

    [Theory]
    [InlineData("127.0.0.1")]      // the launcher's own local endpoints
    [InlineData("192.168.1.30")]   // would expose listeners on the network
    [InlineData("0.0.0.0")]
    [InlineData("127.0.0.255")]
    [InlineData("::1")]
    [InlineData("not-an-address")]
    public void AnythingElseIsRefused(string address) =>
        Assert.ThrowsAny<Exception>(() => ServeCommand.SamePcGuestBind(Options(address)));

    [Fact]
    public void NeedsPeerIpIdentity() =>
        Assert.ThrowsAny<Exception>(() => ServeCommand.SamePcGuestBind(Options("127.0.0.2", PlayerIdentityMode.Session)));
}
