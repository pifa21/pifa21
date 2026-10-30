namespace Pifa21.SelfHost.Signer;

/// <summary>
/// POST /signer/v1/launch-proof: a player's personal key (a21_, from add-player) or a Discord sign-in session (a21s_)
/// in Authorization: Bearer, for a fresh launch assertion. A session counts only while its account is still in
/// players.json, unless the signer lets any Discord account in (<paramref name="anyDiscordAccount"/>), so remove-player
/// always ends access. The key and the assertion are never logged.
/// </summary>
public sealed class LaunchProofEndpoint(PlayerKeyStore store, LaunchProofSigner signer, SessionStore? sessions = null, bool anyDiscordAccount = false)
{
    public (int Status, object Body, string? DiscordId) Handle(string? authorization)
    {
        var presented = authorization is not null && authorization.StartsWith("Bearer ", StringComparison.Ordinal)
            ? authorization["Bearer ".Length..].Trim() : null;
        string? id, name;
        try
        {
            if (presented?.StartsWith(SessionStore.KeyPrefix, StringComparison.Ordinal) == true)
            {
                var session = sessions?.Find(presented);
                var listed = session is null ? null : store.Load().FirstOrDefault(player => player.DiscordId == session.DiscordId);
                (id, name) = session is not null && (anyDiscordAccount || listed is not null) ? (session.DiscordId, listed?.Name ?? session.Name) : (null, null);
            }
            else
            {
                var player = store.Find(presented);
                (id, name) = (player?.DiscordId, player?.Name);
            }
        }
        catch (Exception error) when (error is InvalidDataException or IOException or System.Text.Json.JsonException)
        {
            return (503, new { ok = false, error = "signer_unavailable" }, null);
        }
        if (id is null) return (401, new { ok = false, error = "invalid_key" }, null);
        return (200, new
        {
            ok = true,
            assertion = signer.Issue(id, name),
            discordId = id,
            name,
            expiresInSeconds = signer.LifetimeSeconds,
        }, id);
    }
}
