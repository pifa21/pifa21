using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Pifa21.SelfHost.Signer;

/// <summary>The Discord application the signer signs players in with (Discord Developer Portal, OAuth2).</summary>
/// <param name="PublicUrl">The signer's public base URL, e.g. https://play.example.com/signer. Discord must list
/// PublicUrl + "/v1/discord/callback" as a redirect.</param>
/// <param name="AnyAccount">false (default): only Discord ids in players.json may sign in. true: any Discord account
/// may, and the server's own access rules (play roles, blocks, maintenance) decide who plays.</param>
public sealed record DiscordSettings(string ClientId, string ClientSecret, string PublicUrl, bool AnyAccount, int SessionDays);

/// <summary>Where a step of the sign-in sends the browser next, or the page it shows when there is nowhere to send it.</summary>
public sealed record LoginStep(string? Redirect, int Status = 302, string? Page = null);

/// <summary>
/// Discord sign-in for the launcher, in three steps, so the launcher never sees a Discord token and the signer never
/// sees a launcher session it did not create:
/// <list type="number">
/// <item><c>GET /signer/v1/discord/start?port=&amp;state=&amp;challenge=</c>: the launcher opened the browser here with a
/// loopback port, its own state and a PKCE S256 challenge. The signer remembers them and sends the browser to Discord.</item>
/// <item><c>GET /signer/v1/discord/callback</c>: Discord's redirect. The signer trades the code for a token, reads the
/// account (<c>/users/@me</c>, scope identify only), drops the token, applies the access rule and sends the browser to
/// <c>http://127.0.0.1:&lt;port&gt;/callback</c> with a one-time login code and the launcher's state.</item>
/// <item><c>POST /signer/v1/discord/redeem {code, verifier}</c>: the launcher proves it started this sign-in (the
/// verifier hashes to the challenge) and receives a session key for <c>POST /signer/v1/launch-proof</c>.</item>
/// </list>
/// Pending sign-ins live ten minutes and login codes two, in memory only: a signer restart cancels sign-ins in progress.
/// </summary>
public sealed partial class DiscordLogin
{
    public const string AuthorizeUrl = "https://discord.com/oauth2/authorize";
    public const string TokenUrl = "https://discord.com/api/oauth2/token";
    public const string UserUrl = "https://discord.com/api/users/@me";
    private const int MaximumPending = 1000;
    private static readonly TimeSpan PendingLifetime = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan GrantLifetime = TimeSpan.FromMinutes(2);

    private readonly DiscordSettings _settings;
    private readonly PlayerKeyStore _players;
    private readonly SessionStore _sessions;
    private readonly HttpClient _http;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, Pending> _pending = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Grant> _grants = new(StringComparer.Ordinal);

    private sealed record Pending(int Port, string LauncherState, string Challenge, DateTimeOffset Expires);
    private sealed record Grant(string DiscordId, string? Name, string Challenge, DateTimeOffset Expires);

    [GeneratedRegex("^[A-Za-z0-9_-]{16,128}$")] private static partial Regex StatePattern();
    [GeneratedRegex("^[A-Za-z0-9_-]{43}$")] private static partial Regex ChallengePattern();
    [GeneratedRegex("^[A-Za-z0-9._]{2,32}$")] private static partial Regex UsernamePattern();

    public DiscordLogin(DiscordSettings settings, PlayerKeyStore players, SessionStore sessions, HttpMessageHandler? handler = null, TimeProvider? time = null)
    {
        if (string.IsNullOrWhiteSpace(settings.ClientId) || string.IsNullOrWhiteSpace(settings.ClientSecret))
            throw new ArgumentException("Discord sign-in needs DISCORD_CLIENT_ID and DISCORD_CLIENT_SECRET.");
        if (!Uri.TryCreate(settings.PublicUrl, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps && !url.IsLoopback)
            throw new ArgumentException("SIGNER_PUBLIC_URL must be the signer's https:// address (for example https://play.example.com/signer).");
        if (settings.SessionDays is < 1 or > 365) throw new ArgumentException("SIGNER_SESSION_DAYS must be 1 to 365.");
        _settings = settings;
        _players = players;
        _sessions = sessions;
        _http = handler is null ? new HttpClient() : new HttpClient(handler);
        _http.Timeout = TimeSpan.FromSeconds(20);
        _time = time ?? TimeProvider.System;
    }

    public string RedirectUri => _settings.PublicUrl.TrimEnd('/') + "/v1/discord/callback";

    public LoginStep Start(string? port, string? state, string? challenge)
    {
        if (!int.TryParse(port, out var number) || number is < 1024 or > 65535 || state is null || !StatePattern().IsMatch(state) ||
            challenge is null || !ChallengePattern().IsMatch(challenge))
            return Page(400, "This sign-in link is incomplete. Start the sign-in from the PIFA 21 launcher again.");
        var now = _time.GetUtcNow();
        foreach (var stale in _pending.Where(entry => entry.Value.Expires <= now).Select(entry => entry.Key).ToArray()) _pending.TryRemove(stale, out _);
        if (_pending.Count >= MaximumPending) return Page(503, "Too many sign-ins are in progress. Try again in a few minutes.");
        var id = LaunchProofSigner.Base64Url(RandomNumberGenerator.GetBytes(32));
        _pending[id] = new Pending(number, state, challenge, now + PendingLifetime);
        var query = $"response_type=code&client_id={Uri.EscapeDataString(_settings.ClientId)}&scope=identify" +
                    $"&redirect_uri={Uri.EscapeDataString(RedirectUri)}&state={id}";
        return new LoginStep($"{AuthorizeUrl}?{query}");
    }

    public async Task<LoginStep> CallbackAsync(string? code, string? state, string? error, CancellationToken cancel)
    {
        if (state is null || !_pending.TryRemove(state, out var pending) || pending.Expires <= _time.GetUtcNow())
            return Page(400, "This sign-in has expired or was already used. Start it from the PIFA 21 launcher again.");
        if (error is not null || string.IsNullOrEmpty(code)) return Back(pending, error: error == "access_denied" ? "denied" : "discord_error");

        DiscordAccount? account;
        try { account = await ReadAccountAsync(code, cancel); }
        catch (Exception failure) when (failure is HttpRequestException or TaskCanceledException or JsonException)
        {
            account = null;
        }
        if (account is null) return Back(pending, error: "discord_unavailable");
        if (!_settings.AnyAccount && !_players.Load().Any(player => player.DiscordId == account.Id)) return Back(pending, error: "not_allowed");

        var name = _players.Load().FirstOrDefault(player => player.DiscordId == account.Id)?.Name ?? account.Username;
        var grant = LaunchProofSigner.Base64Url(RandomNumberGenerator.GetBytes(32));
        _grants[grant] = new Grant(account.Id, name, pending.Challenge, _time.GetUtcNow() + GrantLifetime);
        return Back(pending, code: grant);
    }

    /// <summary>The session for a login code, once, to the launcher holding the PKCE verifier; null otherwise.</summary>
    public (string Key, SessionEntry Entry)? Redeem(string? code, string? verifier)
    {
        if (code is null || verifier is null || verifier.Length is < 43 or > 128 || !_grants.TryRemove(code, out var grant) || grant.Expires <= _time.GetUtcNow())
            return null;
        var challenge = LaunchProofSigner.Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(challenge), Encoding.ASCII.GetBytes(grant.Challenge))) return null;
        return _sessions.Create(grant.DiscordId, grant.Name, TimeSpan.FromDays(_settings.SessionDays));
    }

    private sealed record DiscordAccount(string Id, string? Username);

    private async Task<DiscordAccount?> ReadAccountAsync(string code, CancellationToken cancel)
    {
        using var exchange = new HttpRequestMessage(HttpMethod.Post, TokenUrl)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code", ["code"] = code, ["redirect_uri"] = RedirectUri,
            }),
        };
        exchange.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Uri.EscapeDataString(_settings.ClientId)}:{Uri.EscapeDataString(_settings.ClientSecret)}")));
        using var tokenReply = await _http.SendAsync(exchange, cancel);
        if (!tokenReply.IsSuccessStatusCode) return null;
        using var token = JsonDocument.Parse(await tokenReply.Content.ReadAsByteArrayAsync(cancel));
        if (!token.RootElement.TryGetProperty("access_token", out var accessNode) || accessNode.GetString() is not { Length: > 0 } access) return null;

        using var who = new HttpRequestMessage(HttpMethod.Get, UserUrl);
        who.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
        using var userReply = await _http.SendAsync(who, cancel);
        if (!userReply.IsSuccessStatusCode) return null;
        using var user = JsonDocument.Parse(await userReply.Content.ReadAsByteArrayAsync(cancel));
        var id = user.RootElement.TryGetProperty("id", out var idNode) ? idNode.GetString() : null;
        if (!PlayerKeyStore.IsDiscordId(id)) return null;
        // The username, not the display name: it fits the club name and the direct copy's anadius.cfg rule.
        var username = user.RootElement.TryGetProperty("username", out var nameNode) ? nameNode.GetString() : null;
        return new DiscordAccount(id!, username is not null && UsernamePattern().IsMatch(username) ? username : null);
    }

    private static LoginStep Back(Pending pending, string? code = null, string? error = null)
    {
        var query = code is not null ? $"code={code}" : $"error={error}";
        return new LoginStep($"http://127.0.0.1:{pending.Port}/callback?{query}&state={pending.LauncherState}");
    }

    private static LoginStep Page(int status, string message) => new(null, status, message);
}
