using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Pifa21.SelfHost.Launcher;
using Pifa21.SelfHost.Signer;
using Pifa21.UltimateTeam.Server.Http;
using Microsoft.AspNetCore.Builder;
using Xunit;

namespace Pifa21.SelfHost.Tests;

/// <summary>
/// Discord sign-in end to end: the real signer on a loopback port with a fake Discord API, the real launcher sign-in,
/// and a stand-in browser that follows the redirects. The session it yields must produce assertions the server's own
/// verifier accepts.
/// </summary>
public sealed class DiscordSignInTests : IAsyncLifetime
{
    private const string Issuer = "https://play.example.test/signer";
    private const string AliceId = "123456789012345678";
    private readonly TempFolder _root = new();
    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly FakeDiscord _discord = new();
    private WebApplication? _app;
    private PlayerKeyStore _players = null!;
    private SessionStore _sessions = null!;
    private Uri _signer = null!;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_app is not null) await _app.DisposeAsync();
        _root.Dispose();
    }

    private async Task StartSignerAsync(bool anyAccount)
    {
        var port = FreePort();
        _signer = new Uri($"http://127.0.0.1:{port}/signer/");
        _players = new PlayerKeyStore(Path.Combine(_root.Path, "players.json"));
        _sessions = new SessionStore(Path.Combine(_root.Path, "sessions.json"));
        var discord = new DiscordSettings("client-1", "secret-1", $"http://127.0.0.1:{port}/signer", anyAccount, 30);
        _app = SignerHost.Build(new SignerOptions(Issuer, $"http://127.0.0.1:{port}", 60, discord),
            ECDsa.Create(_key.ExportParameters(true)), _players, _sessions, _discord);
        await _app.StartAsync();
    }

    [Fact]
    public async Task AListedPlayerSignsInAndTheSessionProvesLaunches()
    {
        await StartSignerAsync(anyAccount: false);
        _players.Add(AliceId, "Alice", TimeProvider.System);
        using var api = new ServerApi(new Uri("http://127.0.0.1:1"), _signer);

        var signedIn = await SignInAsync(api);

        Assert.StartsWith("a21s_", signedIn.SessionKey);
        Assert.Equal(AliceId, signedIn.DiscordId);
        Assert.Equal("Alice", signedIn.Name);   // the operator's name wins over the Discord username
        Assert.DoesNotContain(signedIn.SessionKey, File.ReadAllText(Path.Combine(_root.Path, "sessions.json")), StringComparison.Ordinal);
        Assert.Equal(0, _discord.TokensLeaked);

        var proof = await api.LaunchProofAsync(signedIn.SessionKey, CancellationToken.None);
        using var verifier = new LaunchAssertionVerifier(_key.ExportSubjectPublicKeyInfoPem(), Issuer);
        Assert.Equal(AliceId, verifier.Verify(proof.Assertion)?.DiscordId);

        // remove-player ends access for sessions too.
        _players.Remove(AliceId);
        await Assert.ThrowsAsync<KeyRejectedException>(() => api.LaunchProofAsync(signedIn.SessionKey, CancellationToken.None));
    }

    [Fact]
    public async Task AnUnlistedAccountIsTurnedAwayByDefault()
    {
        await StartSignerAsync(anyAccount: false);
        using var api = new ServerApi(new Uri("http://127.0.0.1:1"), _signer);
        var error = await Assert.ThrowsAsync<LaunchRefusedException>(() =>
            SignInAsync(api));
        Assert.Contains("player list", error.Message);
        Assert.Empty(_sessions.Load());
    }

    [Fact]
    public async Task AnyAccountModeLetsAnyDiscordAccountInUnderItsUsername()
    {
        await StartSignerAsync(anyAccount: true);
        using var api = new ServerApi(new Uri("http://127.0.0.1:1"), _signer);
        var signedIn = await SignInAsync(api);
        Assert.Equal("alice.discord", signedIn.Name);
        var proof = await api.LaunchProofAsync(signedIn.SessionKey, CancellationToken.None);
        Assert.Equal(AliceId, proof.DiscordId);
    }

    [Fact]
    public async Task ADeniedConsentEndsTheSignIn()
    {
        await StartSignerAsync(anyAccount: true);
        using var api = new ServerApi(new Uri("http://127.0.0.1:1"), _signer);
        var error = await Assert.ThrowsAsync<LaunchRefusedException>(() =>
            SignInAsync(api, deny: true));
        Assert.Contains("cancelled", error.Message);
    }

    [Fact]
    public async Task ALoginCodeNeedsTheVerifierAndWorksOnce()
    {
        var players = new PlayerKeyStore(Path.Combine(_root.Path, "p.json"));
        var sessions = new SessionStore(Path.Combine(_root.Path, "s.json"));
        var login = new DiscordLogin(new DiscordSettings("c", "s", "https://play.example.test/signer", true, 30), players, sessions, _discord);
        var verifier = new string('v', 43);
        var challenge = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var start = login.Start("50000", new string('s', 16), challenge);
        var state = QueryValue(start.Redirect!, "state");
        var back = await login.CallbackAsync("good-code", state, null, CancellationToken.None);
        var code = QueryValue(back.Redirect!, "code");

        Assert.Null(login.Redeem(code, new string('w', 43)));   // wrong verifier, and the code is now spent
        Assert.Null(login.Redeem(code, verifier));
        Assert.Equal(400, (await login.CallbackAsync("good-code", state, null, CancellationToken.None)).Status);   // state reused
    }

    [Theory]
    [InlineData("80", "ssssssssssssssss")]
    [InlineData("50000", "short")]
    [InlineData(null, "ssssssssssssssss")]
    public void ABadStartIsRefused(string? port, string state)
    {
        var login = new DiscordLogin(new DiscordSettings("c", "s", "https://play.example.test/signer", true, 30),
            new PlayerKeyStore(Path.Combine(_root.Path, "p.json")), new SessionStore(Path.Combine(_root.Path, "s.json")), _discord);
        var step = login.Start(port, state, new string('c', 43));
        Assert.Null(step.Redirect);
        Assert.Equal(400, step.Status);
    }

    [Fact]
    public void SessionsExpire()
    {
        var clock = new MovableTime(DateTimeOffset.UtcNow);
        var sessions = new SessionStore(Path.Combine(_root.Path, "s.json"), clock);
        var (key, _) = sessions.Create(AliceId, null, TimeSpan.FromDays(1));
        Assert.NotNull(sessions.Find(key));
        clock.Now = clock.Now.AddDays(2);
        Assert.Null(sessions.Find(key));
    }

    [Fact]
    public void AnAccountKeepsAtMostFiveSessions()
    {
        var sessions = new SessionStore(Path.Combine(_root.Path, "s.json"));
        var keys = Enumerable.Range(0, 7).Select(_ => sessions.Create(AliceId, null, TimeSpan.FromDays(1)).Key).ToList();
        Assert.Equal(SessionStore.MaximumPerAccount, sessions.Load().Count);
        Assert.Null(sessions.Find(keys[0]));
        Assert.NotNull(sessions.Find(keys[^1]));
    }

    private Task? _browser;

    /// <summary>The launcher's sign-in with the stand-in browser; a failing browser step is reported as itself, not a timeout.</summary>
    private async Task<SignedIn> SignInAsync(ServerApi api, bool deny = false)
    {
        try { return await DiscordSignIn.RunAsync(api, url => Browser(url, deny), _ => { }, TimeSpan.FromSeconds(30), CancellationToken.None); }
        catch (LaunchRefusedException) when (_browser is { IsFaulted: true })
        {
            await _browser;
            throw;
        }
    }

    /// <summary>A browser: follows the signer's redirect to Discord, approves (or denies), and follows the redirects back.</summary>
    private void Browser(Uri start, bool deny) => _browser = Task.Run(async () =>
    {
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        // Something else on the PC pokes the launcher's port first; it must be ignored, not end the sign-in.
        var port = int.Parse(QueryValue(start.ToString(), "port"));
        try { await http.GetAsync($"http://127.0.0.1:{port}/favicon.ico"); } catch (HttpRequestException) { }

        var toDiscord = (await http.GetAsync(start)).Headers.Location!;
        Assert.StartsWith(DiscordLogin.AuthorizeUrl, toDiscord.ToString());
        Assert.Equal("identify", QueryValue(toDiscord.ToString(), "scope"));
        var state = QueryValue(toDiscord.ToString(), "state");
        var callback = new Uri(QueryValue(toDiscord.ToString(), "redirect_uri") + (deny ? $"?error=access_denied&state={state}" : $"?code=good-code&state={state}"));
        var reply = await http.GetAsync(callback);
        var toLauncher = reply.Headers.Location ?? throw new InvalidOperationException($"callback {(int)reply.StatusCode}: {await reply.Content.ReadAsStringAsync()}");
        Assert.Equal("127.0.0.1", toLauncher.Host);
        await http.GetAsync(toLauncher);
    });

    private static string QueryValue(string url, string name) =>
        new Uri(url).Query.TrimStart('?').Split('&').Select(pair => pair.Split('=', 2)).First(pair => pair[0] == name)[1] is var value
            ? Uri.UnescapeDataString(value) : "";

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private sealed class MovableTime(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>Discord's token and /users/@me endpoints for one synthetic account.</summary>
    private sealed class FakeDiscord : HttpMessageHandler
    {
        public int TokensLeaked { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            if (request.RequestUri!.ToString() == DiscordLogin.TokenUrl)
            {
                var form = await request.Content!.ReadAsStringAsync(cancel);
                var basic = Encoding.UTF8.GetString(Convert.FromBase64String(request.Headers.Authorization!.Parameter!));
                if (basic != "client-1:secret-1" && basic != "c:s") return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                if (!form.Contains("code=good-code") || !form.Contains("grant_type=authorization_code")) return new HttpResponseMessage(HttpStatusCode.BadRequest);
                return Json("{\"access_token\":\"synthetic-access-token\",\"token_type\":\"Bearer\"}");
            }
            if (request.RequestUri.ToString() == DiscordLogin.UserUrl && request.Headers.Authorization?.Parameter == "synthetic-access-token")
                return Json($"{{\"id\":\"{AliceId}\",\"username\":\"alice.discord\",\"global_name\":\"Alice D\"}}");
            if (request.Headers.Authorization?.Parameter == "synthetic-access-token") TokensLeaked++;
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Json(string json) =>
            new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}
