using System.Collections.Concurrent;
using Aurora21.UltimateTeam.Core.Config;

namespace Aurora21.UltimateTeam.Server.Access;

/// <summary>
/// Each player's launcher friends (Discord accounts), as the launcher sent them with the player's last verified launch
/// (<c>POST /client/launch</c> <c>friends</c>). FIFA's own friends list and invites come from the EA app, so online
/// Friendlies pairing uses these instead: two players are friends only when each one's launcher lists the other. Kept in
/// memory; every launch replaces the player's list.
/// </summary>
public sealed class LauncherFriends
{
    /// <summary>The most friends one launch may name.</summary>
    public const int MaxFriends = 200;

    /// <summary>How long a play-with choice (a tournament match or Play a Friend) stands after the claim that set it.</summary>
    public static readonly TimeSpan PlayWithHold = TimeSpan.FromMinutes(45);

    /// <summary>The server's one instance: the account claim (FutEndpoint) records into it and matchmaking reads it.</summary>
    public static LauncherFriends Shared { get; } = new();

    private readonly ConcurrentDictionary<string, IReadOnlySet<string>> _friends = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (string Target, DateTimeOffset Until)> _playWith = new(StringComparer.Ordinal);

    /// <summary>
    /// Anti Grind (owner, 2026-11-06): a claimed account's friends by account name (the hub's friends list, sent with
    /// <c>POST /antirevival/v1/account</c>). Each name maps to the identity the claim mode gives that account.
    /// </summary>
    public void RecordAccounts(string playerId, IEnumerable<string> friendAccounts)
    {
        _friends[playerId] = friendAccounts.Where(Access.PeerAccounts.IsAccountName).Select(name => Access.PeerAccounts.IdentityOf(name).Id)
            .Where(id => id != playerId).Distinct(StringComparer.Ordinal).Take(MaxFriends).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// The account this player must be paired with in online Friendlies (a tournament fixture or Play a Friend), for
    /// <see cref="PlayWithHold"/>; null or empty clears it.
    /// </summary>
    public void SetPlayWith(string playerId, string? account, DateTimeOffset now)
    {
        if (account is { Length: > 0 } && Access.PeerAccounts.IsAccountName(account) && Access.PeerAccounts.IdentityOf(account).Id != playerId)
        {
            _playWith[playerId] = (Access.PeerAccounts.IdentityOf(account).Id, now + PlayWithHold);
        }
        else
        {
            _playWith.TryRemove(playerId, out _);
        }
    }

    /// <summary>The player this one is reserved for, or null.</summary>
    public string? PlayWith(string playerId, DateTimeOffset now) =>
        _playWith.TryGetValue(playerId, out var entry) && entry.Until > now ? entry.Target : null;

    /// <summary>Whether two online Friendlies searches may pair: neither is reserved for someone else.</summary>
    public bool PlayWithAllows(string first, string second)
    {
        var now = DateTimeOffset.UtcNow;
        var mine = PlayWith(first, now);
        var theirs = PlayWith(second, now);
        return (mine is null || mine == second) && (theirs is null || theirs == first);
    }

    /// <summary>Records a player's launcher friends: Discord ids, invalid ones and the player itself skipped, at most <see cref="MaxFriends"/>.</summary>
    public void Record(string discordId, IEnumerable<string> friendDiscordIds)
    {
        var player = PlayerIdentity.Of(discordId).Id;
        var friends = friendDiscordIds.Where(PlayerAccess.IsDiscordId).Select(id => PlayerIdentity.Of(id).Id)
            .Where(id => id != player).Distinct(StringComparer.Ordinal).Take(MaxFriends).ToHashSet(StringComparer.Ordinal);
        _friends[player] = friends;
    }

    /// <summary>A player's launcher friends (player ids), mutual or not.</summary>
    public IReadOnlyCollection<string> Of(string playerId) =>
        _friends.TryGetValue(playerId, out var friends) ? friends : Array.Empty<string>();

    /// <summary>Whether each player's launcher lists the other.</summary>
    public bool Mutual(string first, string second) =>
        _friends.TryGetValue(first, out var mine) && mine.Contains(second)
        && _friends.TryGetValue(second, out var theirs) && theirs.Contains(first);
}
