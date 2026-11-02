using Aurora21.UltimateTeam.Core.Config;
using Aurora21.UltimateTeam.Server.Access;

namespace Aurora21.UltimateTeam.Server.Panel;

/// <summary>
/// Anti Revival (owner, 2026-10-17): the panel manages every club on this server, whoever owns it. Players here are Anti
/// Revival accounts (kevin, kxyn, …; <see cref="PeerAccounts.IdentityOf"/>), not Discord accounts, so a club's player is
/// found from, in order: the access list (a Discord id, when a hosted server has one), whoever holds that club online
/// right now, and the Anti Revival account named like the club. A club none of these name is still opened, straight from
/// its row (<see cref="ClubOwnerAsync"/>), so the panel can grant to and edit any club.
/// </summary>
public sealed partial class OperatorPanel
{
    /// <summary>Every known player id by persona id (the panel's "discordId" fields carry these ids).</summary>
    private async Task<IReadOnlyDictionary<long, string>> PlayerIdsAsync(CancellationToken cancellationToken)
    {
        var ids = new Dictionary<long, string>(issuer.Access.DiscordByPersona());
        foreach (var (playerId, _, _) in issuer.Presence?.Online() ?? [])
            if (TryIdentity(playerId) is { } online) ids.TryAdd(online.PersonaId, playerId);
        var named = await game.UnitOfWork.RunReadAsync(0, work => work.QueryAsync(
            "SELECT persona_id, display_name FROM ultimateteam.clubs WHERE display_name IS NOT NULL",
            row => (Persona: row.GetInt64(0), Name: row.GetString(1))), cancellationToken);
        foreach (var (persona, name) in named)
        {
            if (name.Trim().Length == 0) continue;
            var account = PeerAccounts.IdentityOf(name.Trim());
            if (account.PersonaId == persona) ids.TryAdd(persona, account.Id);
        }
        return ids;
    }

    private static PlayerIdentity? TryIdentity(string playerId)
    {
        try { return PlayerIdentity.Of(playerId); }
        catch (ArgumentException) { return null; }
    }

    /// <summary>
    /// The player whose club an edit opens: the known player (see the class summary), the server's own local club, or, for a
    /// club no player id names, the club itself by its persona and nucleus ids (the session is keyed by its persona id).
    /// Opening a club names it after the name recorded for that player id (GameContext.ForPlayerAsync); the club's current
    /// name is recorded first, so an edit from the panel never renames a club (kevin stayed kevin, not Player098959).
    /// </summary>
    private async Task<PlayerIdentity> ClubOwnerAsync(ClubSummary club, string? playerId, CancellationToken cancellationToken)
    {
        if (club.PersonaId == players.Local.Player.PersonaId) return players.Local.Player;
        playerId ??= (await PlayerIdsAsync(cancellationToken)).GetValueOrDefault(club.PersonaId);
        var row = (await game.UnitOfWork.RunReadAsync(0, work => work.QueryAsync(
            "SELECT nucleus_id, display_name FROM ultimateteam.clubs WHERE persona_id=@persona",
            reader => (Nucleus: reader.GetInt64(0), Name: reader.IsDBNull(1) ? null : reader.GetString(1)), ("persona", club.PersonaId)), cancellationToken))
            .Cast<(long Nucleus, string? Name)?>().FirstOrDefault() ?? throw new PanelError(404, "That club no longer exists.");
        var owner = playerId is not null && TryIdentity(playerId) is { } known && known.PersonaId == club.PersonaId
            ? known
            : new PlayerIdentity("club-" + club.PersonaId.ToString(System.Globalization.CultureInfo.InvariantCulture), club.PersonaId, row.Nucleus, club.ClubId);
        if (row.Name is { Length: > 0 } name && PlayerNames.Recorded(game.Paths.PlayerNamesPath, owner.Id) != name)
            PlayerNames.Record(game.Paths.PlayerNamesPath, owner.Id, name);
        return owner;
    }
}
