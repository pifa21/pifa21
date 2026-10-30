using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Pifa21.SelfHost.Signer;
using Pifa21.UltimateTeam.Server.Http;
using Microsoft.AspNetCore.Builder;
using Xunit;

namespace Pifa21.SelfHost.Tests;

/// <summary>The signer's admin page over real HTTP: every action, and the guards that keep other pages and hosts out.</summary>
public sealed class AdminPageTests : IAsyncLifetime
{
    private const string Issuer = "https://play.example.test/signer";
    private readonly TempFolder _root = new();
    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly HttpClient _http = new();
    private WebApplication _app = null!;
    private PlayerKeyStore _players = null!;
    private SessionStore _sessions = null!;
    private int _publicPort, _adminPort;

    public async Task InitializeAsync()
    {
        _publicPort = FreePort();
        _adminPort = FreePort();
        _players = new PlayerKeyStore(Path.Combine(_root.Path, "players.json"));
        _sessions = new SessionStore(Path.Combine(_root.Path, "sessions.json"));
        _app = SignerHost.Build(new SignerOptions(Issuer, $"http://127.0.0.1:{_publicPort}", 60, null, $"http://127.0.0.1:{_adminPort}"),
            ECDsa.Create(_key.ExportParameters(true)), _players, _sessions);
        await _app.StartAsync();
    }

    public async Task DisposeAsync()
    {
        await _app.DisposeAsync();
        _http.Dispose();
        _root.Dispose();
    }

    [Fact]
    public async Task ThePageIsServedHardenedOnTheAdminPortOnly()
    {
        using var page = await _http.GetAsync($"http://127.0.0.1:{_adminPort}/admin/");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Contains("PIFA 21 players", await page.Content.ReadAsStringAsync());
        Assert.Equal("DENY", page.Headers.GetValues("X-Frame-Options").Single());
        Assert.Contains("frame-ancestors 'none'", page.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal(HttpStatusCode.OK, (await _http.GetAsync($"http://127.0.0.1:{_adminPort}/admin")).StatusCode);   // redirected to /admin/
        Assert.Equal(HttpStatusCode.OK, (await _http.GetAsync($"http://127.0.0.1:{_adminPort}/admin/admin.js")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _http.GetAsync($"http://127.0.0.1:{_adminPort}/admin/admin.css")).StatusCode);

        // The public port (the one Caddy publishes) never answers for the admin page or its API.
        Assert.Equal(HttpStatusCode.NotFound, (await _http.GetAsync($"http://127.0.0.1:{_publicPort}/admin/")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _http.GetAsync($"http://127.0.0.1:{_publicPort}/admin/api/state")).StatusCode);
    }

    [Fact]
    public async Task AddWithAKeyRenameNewKeyAndRemoveWorkEndToEnd()
    {
        var added = await Admin(HttpMethod.Post, "players", new { discordId = "123456789012345678", name = "Alice", withKey = true });
        var firstKey = added.GetProperty("key").GetString()!;
        Assert.StartsWith("a21_", firstKey);
        Assert.Equal("Alice", await ProofNameAsync(firstKey));

        await Admin(HttpMethod.Post, "players/123456789012345678/name", new { name = "Alice B" });
        Assert.Equal("Alice B", await ProofNameAsync(firstKey));

        var renewed = await Admin(HttpMethod.Post, "players/123456789012345678/key", new { });
        var secondKey = renewed.GetProperty("key").GetString()!;
        Assert.Equal(HttpStatusCode.Unauthorized, await ProofStatusAsync(firstKey));
        Assert.Equal(HttpStatusCode.OK, await ProofStatusAsync(secondKey));

        var state = await Admin(HttpMethod.Get, "state");
        var row = state.GetProperty("players").EnumerateArray().Single();
        Assert.Equal("Alice B", row.GetProperty("name").GetString());
        Assert.DoesNotContain(secondKey, state.GetRawText(), StringComparison.Ordinal);   // keys are shown once, never listed

        await Admin(HttpMethod.Delete, "players/123456789012345678", new { });
        Assert.Equal(HttpStatusCode.Unauthorized, await ProofStatusAsync(secondKey));
        Assert.Empty((await Admin(HttpMethod.Get, "state")).GetProperty("players").EnumerateArray());
    }

    [Fact]
    public async Task ADiscordOnlyPlayerGetsNoKeyAndSignOutEndsTheirSessions()
    {
        var added = await Admin(HttpMethod.Post, "players", new { discordId = "55555", withKey = false });
        Assert.Equal(JsonValueKind.Null, added.GetProperty("key").ValueKind);
        var (session, _) = _sessions.Create("55555", "bob", TimeSpan.FromDays(1));
        Assert.Equal(1, (await Admin(HttpMethod.Get, "state")).GetProperty("players")[0].GetProperty("sessions").GetInt32());

        var ended = await Admin(HttpMethod.Post, "players/55555/sign-out", new { });
        Assert.Equal(1, ended.GetProperty("ended").GetInt32());
        Assert.Equal(HttpStatusCode.Unauthorized, await ProofStatusAsync(session));
    }

    [Fact]
    public async Task MistakesComeBackAsMessages()
    {
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Post, "players", new { discordId = "12ab" })).StatusCode);
        await Admin(HttpMethod.Post, "players", new { discordId = "77777" });
        var duplicate = await Send(HttpMethod.Post, "players", new { discordId = "77777" });
        Assert.Equal(HttpStatusCode.BadRequest, duplicate.StatusCode);
        Assert.Contains("already exists", await duplicate.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Post, "players/99999/key", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Post, "players/77777/name", new { name = "bad\u0007name" })).StatusCode);
    }

    [Theory]
    [InlineData("Host", "evil.example")]          // DNS rebinding: a page on another name resolved to 127.0.0.1
    [InlineData("Sec-Fetch-Site", "cross-site")]  // a fetch from another site in the operator's browser
    [InlineData("Origin", "https://evil.example")]
    public async Task OtherSitesAndHostsAreRefused(string header, string value)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{_adminPort}/admin/api/players")
        {
            Content = new StringContent("{\"discordId\":\"12345\",\"withKey\":true}", Encoding.UTF8, "application/json"),
        };
        if (header == "Host") request.Headers.Host = $"{value}:{_adminPort}";
        else request.Headers.TryAddWithoutValidation(header, value);
        using var response = await _http.SendAsync(request);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(_players.Load());
    }

    [Fact]
    public async Task AFormPostIsRefused()
    {
        // A plain HTML form can post cross-site without a preflight; it cannot send application/json.
        using var response = await _http.PostAsync($"http://127.0.0.1:{_adminPort}/admin/api/players",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["discordId"] = "12345" }));
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
        Assert.Empty(_players.Load());
    }

    [Theory]
    [InlineData("http://0.0.0.0:18450")]
    [InlineData("http://192.168.1.10:18450")]
    [InlineData("https://127.0.0.1:18450")]
    [InlineData("http://127.0.0.1")]
    public void TheAdminListenerMustBeLoopbackHttpWithAPort(string listen) =>
        Assert.Throws<ArgumentException>(() => SignerHost.Build(new SignerOptions(Issuer, "http://127.0.0.1:1", 60, null, listen),
            ECDsa.Create(ECCurve.NamedCurves.nistP256), _players, _sessions));

    private async Task<JsonElement> Admin(HttpMethod method, string path, object? body = null)
    {
        using var response = await Send(method, path, body);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{method} {path}: {(int)response.StatusCode} {text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private async Task<HttpResponseMessage> Send(HttpMethod method, string path, object? body = null)
    {
        using var request = new HttpRequestMessage(method, $"http://127.0.0.1:{_adminPort}/admin/api/{path}");
        if (body is not null) request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        return await _http.SendAsync(request);
    }

    private async Task<HttpStatusCode> ProofStatusAsync(string key)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{_publicPort}/signer/v1/launch-proof");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        using var response = await _http.SendAsync(request);
        return response.StatusCode;
    }

    private async Task<string?> ProofNameAsync(string key)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{_publicPort}/signer/v1/launch-proof");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        using var response = await _http.SendAsync(request);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        using var verifier = new LaunchAssertionVerifier(_key.ExportSubjectPublicKeyInfoPem(), Issuer);
        return verifier.Verify(json.RootElement.GetProperty("assertion").GetString())?.Name;
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
