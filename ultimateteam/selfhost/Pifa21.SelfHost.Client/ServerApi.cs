using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Pifa21.SelfHost.Launcher;

/// <summary>A launch proof from the signer: the assertion and the player it names.</summary>
public sealed record LaunchProof(string Assertion, string DiscordId, string? Name);

/// <summary>The server's answer to POST /client/launch: the one-time game code and the address FIFA connects to.</summary>
public sealed record LaunchGrant(string Code, string GameAddress, long? PersonaId, int ExpiresInSeconds);

/// <summary>
/// The HTTPS calls a launch makes: the server's /client/* API and the signer's launch-proof endpoint. Plain HTTP is
/// allowed only to a loopback host (local tests). The player key, assertions and codes never go into a URL or a log.
/// </summary>
public sealed class ServerApi : IDisposable
{
    public const string LauncherVersion = "pifa21-selfhost/0.1.0";
    private readonly HttpClient _http;
    private readonly Uri _server;
    private readonly Uri _signer;

    public ServerApi(Uri server, Uri signer, HttpMessageHandler? handler = null)
    {
        _server = RequireSecure(server);
        _signer = RequireSecure(signer);
        _http = handler is null ? new HttpClient() : new HttpClient(handler);
        _http.Timeout = TimeSpan.FromSeconds(60);
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(LauncherVersion.Replace('/', '-'));
    }

    public Uri Server => _server;

    /// <summary>The signer's base URL (ending in a slash).</summary>
    public Uri Signer => _signer;

    public static Uri RequireSecure(Uri uri)
    {
        if (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)) return uri;
        throw new ContractException($"{uri.GetLeftPart(UriPartial.Authority)} must use HTTPS (plain HTTP only to this PC).");
    }

    public async Task<HealthReport> HealthAsync(string? discordId, string? name, CancellationToken cancel)
    {
        var query = discordId is null ? string.Empty : $"?discord={Uri.EscapeDataString(discordId)}&name={Uri.EscapeDataString(name ?? string.Empty)}";
        using var document = await GetJsonAsync(new Uri(_server, "/client/health" + query), cancel);
        return ClientContract.ParseHealth(document.RootElement);
    }

    /// <summary>Whether the signer offers Discord sign-in (its GET /signer/v1/health); false when it cannot be asked.</summary>
    public async Task<bool> DiscordSignInAsync(CancellationToken cancel)
    {
        try
        {
            using var document = await GetJsonAsync(new Uri(_signer, "v1/health"), cancel);
            return ClientContract.Flag(document.RootElement, "discord");
        }
        catch (Exception error) when (error is HttpRequestException or ContractException or TaskCanceledException && !cancel.IsCancellationRequested)
        {
            return false;
        }
    }

    public async Task<InstallManifest> InstallManifestAsync(CancellationToken cancel)
    {
        using var document = await GetJsonAsync(new Uri(_server, "/client/install/manifest.json"), cancel);
        return ClientContract.ParseInstallManifest(document.RootElement);
    }

    public async Task<IReadOnlyList<ManifestFile>> TrustManifestAsync(CancellationToken cancel)
    {
        using var document = await GetJsonAsync(new Uri(_server, "/client/trust-anchors/manifest.json"), cancel);
        return ClientContract.ParseTrustManifest(document.RootElement);
    }

    public Task<Stream> OpenInstallFileAsync(string name, CancellationToken cancel) =>
        _http.GetStreamAsync(new Uri(_server, "/client/install/" + Uri.EscapeDataString(name)), cancel);

    public Task<byte[]> TrustAnchorAsync(string name, CancellationToken cancel) =>
        _http.GetByteArrayAsync(new Uri(_server, "/client/trust-anchors/" + Uri.EscapeDataString(name)), cancel);

    /// <summary>Trades the player's personal key for a fresh assertion (the signer's POST /signer/v1/launch-proof).</summary>
    public async Task<LaunchProof> LaunchProofAsync(string playerKey, CancellationToken cancel)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_signer, "v1/launch-proof"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", playerKey);
        request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        using var response = await _http.SendAsync(request, cancel);
        using var document = await ReadJsonAsync(response, cancel);
        var root = document.RootElement;
        if (response.StatusCode == HttpStatusCode.Unauthorized) throw new KeyRejectedException("The signer did not accept your player key or Discord sign-in; run login again, or ask the server operator for a new key.");
        if (!response.IsSuccessStatusCode || !ClientContract.Flag(root, "ok"))
            throw new LaunchRefusedException($"The signer refused the launch proof ({(int)response.StatusCode} {ClientContract.Text(root, "error")}).");
        var assertion = ClientContract.Text(root, "assertion");
        var id = ClientContract.Text(root, "discordId");
        if (assertion is null || id is null) throw new ContractException("The signer's reply has no assertion or player id.");
        return new LaunchProof(assertion, id, ClientContract.Text(root, "name"));
    }

    /// <summary>Redeems a Discord sign-in's one-time code with its PKCE verifier (the signer's POST /v1/discord/redeem).</summary>
    public async Task<SignedIn> RedeemDiscordAsync(string code, string verifier, CancellationToken cancel)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_signer, "v1/discord/redeem"))
        {
            Content = new StringContent(JsonSerializer.Serialize(new { code, verifier }), Encoding.UTF8, "application/json"),
        };
        using var response = await _http.SendAsync(request, cancel);
        using var document = await ReadJsonAsync(response, cancel);
        var root = document.RootElement;
        var key = ClientContract.Text(root, "sessionKey");
        var id = ClientContract.Text(root, "discordId");
        if (!response.IsSuccessStatusCode || !ClientContract.Flag(root, "ok") || key is null || id is null)
            throw new LaunchRefusedException("The signer did not accept the Discord sign-in; start it again.");
        var expires = root.TryGetProperty("expires", out var node) && node.TryGetDateTimeOffset(out var when) ? when : (DateTimeOffset?)null;
        return new SignedIn(key, id, ClientContract.Text(root, "name"), expires);
    }

    /// <summary>POST /client/launch. Only a 200 with ok, a 40-hex code and an IPv4 game address permits Play.</summary>
    public async Task<LaunchGrant> LaunchAsync(LaunchProof proof, string? windowsBuild, string? fallbackAddress, CancellationToken cancel)
    {
        var body = JsonSerializer.Serialize(new { discordId = proof.DiscordId, discordName = proof.Name ?? string.Empty, launcher = LauncherVersion, assertion = proof.Assertion });
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_server, "/client/launch"))
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        if (windowsBuild is not null) request.Headers.TryAddWithoutValidation("X-PIFA21-Windows", windowsBuild);
        using var response = await _http.SendAsync(request, cancel);
        using var document = await ReadJsonAsync(response, cancel);
        var root = document.RootElement;
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            var wait = response.Headers.RetryAfter?.Delta is { } delta ? Math.Clamp((int)delta.TotalSeconds, 1, 3600) : 60;
            throw new LaunchRefusedException($"Too many launches; try again in {wait} seconds.");
        }
        if (response.StatusCode != HttpStatusCode.OK || !ClientContract.Flag(root, "ok"))
        {
            var message = ClientContract.OneLine(ClientContract.Text(root, "message"), 240) ?? ClientContract.Text(root, "error") ?? "refused";
            throw new LaunchRefusedException($"The server refused the launch ({(int)response.StatusCode}): {message}");
        }
        var code = ClientContract.Text(root, "code");
        if (code is null || !ClientContract.GameCodePattern().IsMatch(code)) throw new ContractException("The server's launch reply has no valid game code.");
        var address = ClientContract.Text(root, "gameAddress");
        if (!ClientContract.IsIPv4(address)) address = fallbackAddress;
        if (!ClientContract.IsIPv4(address)) throw new ContractException("The server's launch reply has no IPv4 game address.");
        var persona = root.TryGetProperty("personaId", out var personaNode) && personaNode.TryGetInt64(out var id) ? id : (long?)null;
        var expires = root.TryGetProperty("expiresInSeconds", out var expiresNode) && expiresNode.TryGetInt32(out var seconds) ? seconds : 0;
        return new LaunchGrant(code, address!, persona, expires);
    }

    private async Task<JsonDocument> GetJsonAsync(Uri uri, CancellationToken cancel)
    {
        using var response = await _http.GetAsync(uri, cancel);
        if (!response.IsSuccessStatusCode) throw new ContractException($"{uri.AbsolutePath} answered {(int)response.StatusCode}.");
        return await ReadJsonAsync(response, cancel);
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, CancellationToken cancel)
    {
        var bytes = await response.Content.ReadAsByteArrayAsync(cancel);
        if (bytes.Length > 1 << 20) throw new ContractException("A reply was larger than 1 MiB.");
        try { return JsonDocument.Parse(bytes.Length == 0 ? "{}"u8.ToArray() : bytes); }
        catch (JsonException) { throw new ContractException($"{response.RequestMessage?.RequestUri?.AbsolutePath} did not answer JSON ({(int)response.StatusCode})."); }
    }

    public void Dispose() => _http.Dispose();
}

public class LaunchRefusedException(string message) : Exception(message);

/// <summary>The signer did not accept the saved key or Discord sign-in (401), so the player needs a new one.</summary>
public sealed class KeyRejectedException(string message) : LaunchRefusedException(message);
