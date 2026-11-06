using System.Text.RegularExpressions;

namespace AntiRevival.Launcher;

/// <summary>
/// The game account name rule (3-16 letters, digits, '_', '.' or '-'), the same both games' servers apply. Accounts are
/// no longer chosen or typed in the launcher (owner, 2026-11-06): the player's Discord account is their identity and the
/// Anti Grind hub links it to one game account.
/// </summary>
internal static partial class AccountProfiles
{
    /// <summary>Null when valid, otherwise why.</summary>
    public static string? Problem(string account) =>
        !AccountName().IsMatch(account ?? "") ? "Account names are 3-16 letters, digits, '_', '.' or '-' (no spaces)." : null;

    [GeneratedRegex("^[A-Za-z0-9_.-]{3,16}$")]
    private static partial Regex AccountName();
}
