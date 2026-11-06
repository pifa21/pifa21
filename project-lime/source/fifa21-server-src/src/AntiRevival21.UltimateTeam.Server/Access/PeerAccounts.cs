using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Aurora21.UltimateTeam.Core.Config;
using Aurora21.UltimateTeam.Core.Sessions;

namespace Aurora21.UltimateTeam.Server.Access;

/// <summary>
/// Anti Revival account profiles for the peer-IP identity mode. Without a claim every peer IPv4 is its own player
/// (<see cref="PlayerIdentity.FromPeerAddress"/>). The Anti Revival launcher claims a named account for the address it plays
/// from (<c>POST /antirevival/v1/account</c> with the host's claim token): from then on that address is the account's own
/// player (<see cref="PlayerIdentity.Of"/> of a number derived from the name), with the account name as its persona and,
/// when given, its chosen team as its club name. One address plays one account; an account in use from another
/// address is refused. Claims live for this server process only; the launcher claims again each session.
/// </summary>
public static partial class PeerAccounts
{
    private static readonly ConcurrentDictionary<string, string> Claims = new(StringComparer.Ordinal);
    private static readonly object ClaimGate = new();
    private static byte[]? _token;

    /// <summary>The token the launcher gave this host (environment ULTIMATETEAM21_ACCOUNT_CLAIM_TOKEN); claims are off without one.</summary>
    public static bool Enabled => _token is not null;

    public static void Configure(string? token) =>
        _token = string.IsNullOrWhiteSpace(token) || token.Length < 16 ? null : Encoding.UTF8.GetBytes(token);

    /// <summary>True when <paramref name="token"/> is this host's claim token (compared in constant time).</summary>
    public static bool TokenMatches(string? token) =>
        _token is not null && token is not null && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(token), _token);

    /// <summary>Whether a text is a valid account name (the claim's rule: 3-16 letters, digits, '_', '.' or '-').</summary>
    public static bool IsAccountName(string? name) => name is not null && AccountName().IsMatch(name);

    /// <summary>The account identity claimed for this peer address, or null (the address then is its own player).</summary>
    public static PlayerIdentity? IdentityFor(string address) =>
        Claims.TryGetValue(address, out var account) ? IdentityOf(account) : null;

    /// <summary>A stable 18-digit identity id for an account name (case-insensitive), in the 5-32 digit range of shared ids.</summary>
    public static PlayerIdentity IdentityOf(string account)
    {
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes("anti-revival-account:" + account.ToLowerInvariant()));
        var number = System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(digest) % 100_000_000_000_000_000UL;
        return PlayerIdentity.Of("7" + number.ToString("D17", System.Globalization.CultureInfo.InvariantCulture));
    }

    public sealed record ClaimResult(int Status, string? Error, PlayerIdentity? Player);

    /// <summary>Validates and records a claim; the caller has checked nothing.</summary>
    public static ClaimResult Claim(string address, string? token, string? account, string? team, PlayerRegistry players,
        RuntimePaths paths)
    {
        if (_token is null) return new(404, "account_claims_disabled", null);
        if (token is null || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(token), _token))
            return new(401, "bad_claim_token", null);
        if (account is null || !AccountName().IsMatch(account))
            return new(400, "account_name_invalid", null);
        if (team is { Length: > 0 } && !TeamName().IsMatch(team))
            return new(400, "team_name_invalid", null);
        var player = IdentityOf(account);
        var clubRules = players.Local.Game.Rules.Club.ClubNames;
        // The team is used exactly as typed: refuse what the club rules would cut or clean instead of changing it silently.
        if (team is { Length: > 0 } && (team.Length > clubRules.NameMaxLength || ClubNames.Exact(player.Id, team, clubRules)?.Name != team))
            return new(400, team.Length > clubRules.NameMaxLength ? "team_name_too_long" : "team_name_invalid", null);

        lock (ClaimGate)
        {
            foreach (var (other, claimed) in Claims)
            {
                if (other != address && string.Equals(claimed, account, StringComparison.OrdinalIgnoreCase) && players.IsInUse(player.Id))
                    return new(409, "account_in_use_elsewhere", null);
            }
            if (Claims.TryGetValue(address, out var current) && !string.Equals(current, account, StringComparison.OrdinalIgnoreCase)
                && players.IsInUse(IdentityOf(current).Id))
                return new(409, "address_playing_another_account", null);
            if (players.IsInUse(PlayerIdentity.FromPeerAddress(address).Id))
                return new(409, "address_playing_without_account", null);

            // A new name or team changes the club the game is served, so it is refused (and nothing recorded) while that
            // club is in use, and an open idle club is closed so its next open serves the new values.
            var nameChanges = PlayerNames.Recorded(paths.PlayerNamesPath, player.Id) != account;
            var teamChanges = team is { Length: > 0 } && PlayerNames.Recorded(paths.PlayerTeamsPath, player.Id) != team;
            if ((nameChanges || teamChanges) && players.IsInUse(player.Id))
                return new(409, "account_in_use", null);
            if (nameChanges)
            {
                PlayerNames.Record(paths.PlayerNamesPath, player.Id, account);
            }
            if (teamChanges)
            {
                PlayerNames.Record(paths.PlayerTeamsPath, player.Id, team!);
            }
            if ((nameChanges || teamChanges) && !players.CloseIfIdle(player.Id))
                return new(409, "account_in_use", null);
            Claims[address] = account;
        }
        return new(200, null, player);
    }

    /// <summary>Forgets every claim (a new server process starts empty; tests start each case clean).</summary>
    public static void Clear() => Claims.Clear();

    /// <summary>The account an address has claimed, or null.</summary>
    public static string? AccountFor(string address) => Claims.TryGetValue(address, out var account) ? account : null;

    /// <summary>The address as the identity layer names it (IPv4, mapped IPv6 unwrapped).</summary>
    public static string? Normalize(IPAddress? peer) =>
        peer is null ? null : (peer.IsIPv4MappedToIPv6 ? peer.MapToIPv4() : peer).ToString();

    [GeneratedRegex("^[A-Za-z0-9_.-]{3,16}$")]
    private static partial Regex AccountName();

    [GeneratedRegex("^[A-Za-z0-9 _.'-]{3,30}$")]
    private static partial Regex TeamName();
}
