using System.Text.Json.Nodes;
using Aurora21.UltimateTeam.Core.Config;
using Aurora21.UltimateTeam.Server.Access;
using Xunit;

namespace Aurora21.UltimateTeam.Tests.Core;

/// <summary>
/// Anti Revival (owner, 2026-10-17): the panel manages every club on the server. An Anti Revival account's club (kevin,
/// kxyn, …: no Discord account) takes grants and edits, a club no player id names is still opened from its row, and a
/// connected account shows online.
/// </summary>
public sealed partial class OperatorPanelTests
{
    private static async Task<long> AccountClubAsync(Setup setup, string account)
    {
        var identity = PeerAccounts.IdentityOf(account);
        using (await setup.Runtime.Game.ForPlayerAsync(identity)) { }
        await setup.Runtime.Game.UnitOfWork.RunAsync(0, "test-name-club", work => work.ExecuteAsync(
            "UPDATE ultimateteam.clubs SET display_name=@name WHERE persona_id=@persona", ("name", account), ("persona", identity.PersonaId)), CancellationToken.None);
        return identity.PersonaId;
    }

    [Fact]
    public async Task AnAntiRevivalAccountsClubTakesCardsItemsAndEdits()
    {
        using var setup = await CreateAsync();
        var persona = await AccountClubAsync(setup, "kevin");
        // The error the owner hit (10-17): "That club belongs to no known player".
        Assert.Equal(200, (await Send(setup.Panel, "PATCH", $"/panel/api/players/{persona}", Body(new { op = "grantCard", card = "158023:93:1", count = 1 }))).Status);
        var consumable = (await ItemRowsAsync(setup, "consumables")).First()!;
        Assert.Equal(200, (await Send(setup.Panel, "PATCH", $"/panel/api/players/{persona}", GrantItem(consumable["key"]!.GetValue<string>(), 3))).Status);
        var items = await NewItemsAsync(setup, persona);
        // Opening the club for the grant kept its name (it used to become Player098959).
        Assert.Equal("kevin", await setup.Runtime.Game.UnitOfWork.RunReadAsync(0, work => work.ScalarAsync<string>(
            "SELECT display_name FROM ultimateteam.clubs WHERE persona_id=@persona", ("persona", persona)), CancellationToken.None));
        Assert.Contains(items, item => item!["resourceId"]!.GetValue<long>() == 158023);
        Assert.Contains(items, item => item!["resourceId"]!.GetValue<long>() == consumable["resourceId"]!.GetValue<long>());
        // The players list names its player, so every edit opens the same session the game uses.
        var players = (await Send(setup.Panel, "GET", "/panel/api/players")).Json!["players"]!.AsArray();
        var row = players.Single(player => player!["id"]!.GetValue<long>() == persona)!;
        Assert.Equal(PeerAccounts.IdentityOf("kevin").Id, row["discordId"]!.GetValue<string>());
    }

    [Fact]
    public async Task AClubNoPlayerIdNamesIsStillOpenedForGrants()
    {
        using var setup = await CreateAsync();
        // A club made by an earlier unnamed connection (a peer-address identity): no account, no access row, not online.
        var orphan = PlayerIdentity.FromPeerAddress("192.0.2.77");
        using (await setup.Runtime.Game.ForPlayerAsync(orphan)) { }
        Assert.Equal(200, (await Send(setup.Panel, "PATCH", $"/panel/api/players/{orphan.PersonaId}", Body(new { op = "grantCard", card = "158023:93:1", count = 1 }))).Status);
        Assert.Contains(await NewItemsAsync(setup, orphan.PersonaId), item => item!["resourceId"]!.GetValue<long>() == 158023);
    }

    [Fact]
    public async Task AConnectedAccountShowsOnline()
    {
        using var setup = await CreateAsync();
        var persona = await AccountClubAsync(setup, "kxyn");
        using var connection = setup.Issuer.Presence!.Enter(PeerAccounts.IdentityOf("kxyn").Id, () => { }, "192.168.1.5");
        var players = (await Send(setup.Panel, "GET", "/panel/api/players")).Json!["players"]!.AsArray();
        Assert.True(players.Single(player => player!["id"]!.GetValue<long>() == persona)!["online"]!.GetValue<bool>());
        var dashboard = (await Send(setup.Panel, "GET", "/panel/api/dashboard")).Json!;
        Assert.Contains("kxyn", dashboard.ToJsonString(), StringComparison.Ordinal);
    }
}
