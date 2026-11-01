using System.Net;
using Aurora21.UltimateTeam.Core.Config;
using Aurora21.UltimateTeam.Core.Data.Repositories;
using Aurora21.UltimateTeam.Core.Sessions;
using Aurora21.UltimateTeam.Server.Access;
using Aurora21.UltimateTeam.Server.Http;
using Xunit;

namespace Aurora21.UltimateTeam.Tests.Api;

/// <summary>
/// Anti Revival account profiles in the peer-IP mode: a launcher claims a named account (and optionally a team) for the
/// address it plays from; the account is then that address's own player, its persona named after the account and its
/// club after the team. One class, so the static claim table is never shared between parallel tests.
/// </summary>
public sealed class AntiRevivalAccountTests : IDisposable
{
    private const string Token = "test-claim-token-0123456789abcdef";

    public AntiRevivalAccountTests()
    {
        PeerAccounts.Clear();
        PeerAccounts.Configure(Token);
    }

    public void Dispose()
    {
        PeerAccounts.Clear();
        PeerAccounts.Configure(null);
    }

    private static PeerAccounts.ClaimResult Claim(PlayerRegistry players, string address, string account, string? team = null,
        string token = Token) => PeerAccounts.Claim(address, token, account, team, players, players.Local.Game.Paths);

    [Fact]
    public void AnAccountNameIsAStableIdentityOfItsOwn()
    {
        var kevin = PeerAccounts.IdentityOf("kevin");
        Assert.Equal(kevin, PeerAccounts.IdentityOf("KEVIN"));
        Assert.NotEqual(kevin.Id, PeerAccounts.IdentityOf("regeed").Id);
        Assert.NotEqual(kevin.PersonaId, PeerAccounts.IdentityOf("kxyn").PersonaId);
        Assert.Matches("^7[0-9]{17}$", kevin.Id);
        Assert.NotEqual(kevin.Id, PlayerIdentity.FromPeerAddress("192.168.1.20").Id);
    }

    [Fact]
    public void ClaimsAreRefusedWithoutTheTokenOrWithInvalidNames()
    {
        using var rt = TestRuntime.Create();
        using var players = new PlayerRegistry(rt.Fut, new PlayerRegistryOptions { MaxOpenClubs = 8 }, shared: true);

        Assert.Equal((401, "bad_claim_token"), Status(Claim(players, "192.168.1.30", "regeed", token: "wrong-token-wrong-token")));
        Assert.Equal((400, "account_name_invalid"), Status(Claim(players, "192.168.1.30", "a")));
        Assert.Equal((400, "account_name_invalid"), Status(Claim(players, "192.168.1.30", "kevin smith")));
        Assert.Equal((400, "team_name_invalid"), Status(Claim(players, "192.168.1.30", "regeed", "Bad<Team>")));
        Assert.Equal((400, "team_name_too_long"), Status(Claim(players, "192.168.1.30", "regeed", "A Very Long Team Name")));
        Assert.Null(PeerAccounts.AccountFor("192.168.1.30"));

        PeerAccounts.Configure(null);
        Assert.Equal((404, "account_claims_disabled"), Status(Claim(players, "192.168.1.30", "regeed")));
    }

    [Fact]
    public void AClaimedAddressPlaysTheAccountWithItsNameAndTeam()
    {
        using var rt = TestRuntime.Create();
        using var players = new PlayerRegistry(rt.Fut, new PlayerRegistryOptions { MaxOpenClubs = 8 }, shared: true);

        var claim = Claim(players, "192.168.1.31", "regeed", "Regeed United");
        Assert.Equal(200, claim.Status);
        var player = FutEndpoint.PlayerFor(IPAddress.Parse("192.168.1.31"), players);
        Assert.Equal(PeerAccounts.IdentityOf("regeed"), player);

        using var lease = players.Acquire(player);
        Assert.Equal("regeed", lease.Session.Game.Config.DisplayName);
        Assert.Equal("Regeed United", lease.Session.Game.Config.ClubName);
        Assert.Equal("REG", lease.Session.Game.Config.ClubAbbr);
        Assert.Equal("regeed", lease.Session.Game.InUnit(uow => uow.DisplayNameAsync()));

        // An address that claimed nothing is still its own player, as before.
        Assert.Equal(PlayerIdentity.FromPeerAddress("192.168.1.99"), FutEndpoint.PlayerFor(IPAddress.Parse("192.168.1.99"), players));
    }

    [Fact]
    public void ANameIsOneAccountWhateverItsCase()
    {
        using var rt = TestRuntime.Create();
        using var players = new PlayerRegistry(rt.Fut, new PlayerRegistryOptions { MaxOpenClubs = 8 }, shared: true);
        Assert.Equal(200, Claim(players, "192.168.1.80", "kevin").Status);
        long club;
        using (var first = players.Acquire(FutEndpoint.PlayerFor(IPAddress.Parse("192.168.1.80"), players)))
        {
            club = first.Session.Game.ClubId;
        }
        // Another PC (once the first is idle) typing "KEVIN" reaches the same account and club, not a second one.
        Assert.Equal(200, Claim(players, "192.168.1.81", "KEVIN").Status);
        using var second = players.Acquire(FutEndpoint.PlayerFor(IPAddress.Parse("192.168.1.81"), players));
        Assert.Equal(PeerAccounts.IdentityOf("kevin"), second.Session.Game.Player);
        Assert.Equal(club, second.Session.Game.ClubId);
    }

    [Fact]
    public void AccountsAreIsolatedFromEachOther()
    {
        using var rt = TestRuntime.Create();
        using var players = new PlayerRegistry(rt.Fut, new PlayerRegistryOptions { MaxOpenClubs = 8 }, shared: true);
        Assert.Equal(200, Claim(players, "192.168.1.40", "kevin", "Kevin Stars").Status);
        Assert.Equal(200, Claim(players, "192.168.1.41", "kxyn", "Kxyn Club").Status);

        using var kevin = players.Acquire(FutEndpoint.PlayerFor(IPAddress.Parse("192.168.1.40"), players));
        using var kxyn = players.Acquire(FutEndpoint.PlayerFor(IPAddress.Parse("192.168.1.41"), players));
        Assert.NotEqual(kevin.Session.Game.Player.PersonaId, kxyn.Session.Game.Player.PersonaId);
        Assert.NotEqual(kevin.Session.Game.ClubId, kxyn.Session.Game.ClubId);
        Assert.Equal(("kevin", "Kevin Stars"), (kevin.Session.Game.Config.DisplayName, kevin.Session.Game.Config.ClubName));
        Assert.Equal(("kxyn", "Kxyn Club"), (kxyn.Session.Game.Config.DisplayName, kxyn.Session.Game.Config.ClubName));
    }

    [Fact]
    public void AnAccountInUseCannotBeClaimedFromAnotherAddress()
    {
        using var rt = TestRuntime.Create();
        using var players = new PlayerRegistry(rt.Fut, new PlayerRegistryOptions { MaxOpenClubs = 8 }, shared: true);
        Assert.Equal(200, Claim(players, "192.168.1.50", "kevin").Status);
        using (players.Acquire(PeerAccounts.IdentityOf("kevin")))
        {
            Assert.Equal((409, "account_in_use_elsewhere"), Status(Claim(players, "192.168.1.51", "kevin")));
            Assert.Null(PeerAccounts.AccountFor("192.168.1.51"));
            // Nor can the playing address switch to another account mid-session.
            Assert.Equal((409, "address_playing_another_account"), Status(Claim(players, "192.168.1.50", "regeed")));
        }
        // Once kevin's club is idle (the game left), another PC may take the account.
        Assert.Equal(200, Claim(players, "192.168.1.51", "kevin").Status);
    }

    [Fact]
    public void ANewTeamReplacesTheNameOfAnIdleOpenClubAndIsRefusedWhileTheClubIsInUse()
    {
        using var rt = TestRuntime.Create();
        using var players = new PlayerRegistry(rt.Fut, new PlayerRegistryOptions { MaxOpenClubs = 8 }, shared: true);
        var regeed = PeerAccounts.IdentityOf("regeed");
        Assert.Equal(200, Claim(players, "192.168.1.60", "regeed", "First Team").Status);
        using (var first = players.Acquire(regeed))
        {
            Assert.Equal("First Team", first.Session.Game.Config.ClubName);
            // In use: the change is refused, not left half-applied.
            Assert.Equal((409, "account_in_use"), Status(Claim(players, "192.168.1.60", "regeed", "Second Team")));
        }
        // The refused team was not recorded; the open club still serves the old name until a retry while idle applies it.
        Assert.Equal("First Team", PlayerNames.Recorded(players.Local.Game.Paths.PlayerTeamsPath, regeed.Id));
        Assert.True(players.IsOpen(regeed.Id));
        Assert.Equal(200, Claim(players, "192.168.1.60", "regeed", "Second Team").Status);
        Assert.False(players.IsOpen(regeed.Id));
        using var second = players.Acquire(regeed);
        Assert.Equal("Second Team", second.Session.Game.Config.ClubName);
    }

    [Fact]
    public void NamesAndTeamsPersistAcrossAServerRestart()
    {
        using var rt = TestRuntime.Create();
        using (var players = new PlayerRegistry(rt.Fut, new PlayerRegistryOptions { MaxOpenClubs = 8 }, shared: true))
        {
            Assert.Equal(200, Claim(players, "192.168.1.70", "kxyn", "Kxyn Club").Status);
            using var lease = players.Acquire(PeerAccounts.IdentityOf("kxyn"));
            Assert.Equal("Kxyn Club", lease.Session.Game.Config.ClubName);
        }
        PeerAccounts.Clear(); // a restarted server has no claims in memory

        using var restarted = new PlayerRegistry(rt.Fut, new PlayerRegistryOptions { MaxOpenClubs = 8 }, shared: true);
        // The account's club, name and team are on disk; claiming again without a team keeps the saved team.
        Assert.Equal(200, Claim(restarted, "192.168.1.71", "kxyn").Status);
        using var again = restarted.Acquire(FutEndpoint.PlayerFor(IPAddress.Parse("192.168.1.71"), restarted));
        Assert.Equal(("kxyn", "Kxyn Club"), (again.Session.Game.Config.DisplayName, again.Session.Game.Config.ClubName));
    }

    private static (int, string?) Status(PeerAccounts.ClaimResult result) => (result.Status, result.Error);
}
