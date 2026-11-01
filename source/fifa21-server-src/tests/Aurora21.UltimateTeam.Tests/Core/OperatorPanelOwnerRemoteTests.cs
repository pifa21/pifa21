using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Aurora21.UltimateTeam.Server.Panel;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Aurora21.UltimateTeam.Tests.Core;

/// <summary>
/// The owner's remote Admin Panel (owner, 2026-10-18: "kxyn still has 52 million coins"): the panel on the owner's PC
/// changes the account on the host where it is played. Only requests signed with the owner's private key run, each once,
/// on the server it names, within two minutes; the host's own panel applies and audits them.
/// </summary>
public sealed partial class OperatorPanelTests
{
    private static readonly IPAddress OwnerAddress = IPAddress.Parse("203.0.113.9");

    /// <summary>An HttpClient whose requests are answered in-process by the host's remote admin route.</summary>
    private sealed class HostRoute(OwnerRemoteAdmin route, OperatorPanel? panel) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var context = new DefaultHttpContext();
            context.Request.Method = request.Method.Method;
            context.Request.Path = request.RequestUri!.AbsolutePath;
            context.Request.QueryString = new QueryString(request.RequestUri.Query);
            context.Connection.RemoteIpAddress = OwnerAddress;
            foreach (var header in request.Headers) context.Request.Headers[header.Key] = header.Value.ToArray();
            var bytes = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
            context.Request.Body = new MemoryStream(bytes);
            context.Request.ContentLength = bytes.Length;
            context.Request.ContentType = request.Content?.Headers.ContentType?.ToString();
            context.Response.Body = new MemoryStream();
            await route.HandleAsync(context, panel, NullLogger.Instance);
            var reply = new HttpResponseMessage((HttpStatusCode)context.Response.StatusCode) { Content = new ByteArrayContent(((MemoryStream)context.Response.Body).ToArray()) };
            if (context.Response.ContentType is { } type) reply.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(type);
            return reply;
        }
    }

    private static HttpClient HostClient(OwnerRemoteAdmin route, OperatorPanel? panel) =>
        new(new HostRoute(route, panel)) { BaseAddress = new Uri("http://198.51.100.20:8090/") };

    private static async Task<(int Status, JsonNode? Json, IHeaderDictionary Headers)> ViaProxy(RemotePanelProxy proxy, string method, string path,
        string? body = null, string? cookie = null)
    {
        var context = new DefaultHttpContext();
        var query = path.IndexOf('?');
        context.Request.Method = method;
        context.Request.Path = query < 0 ? path : path[..query];
        if (query >= 0) context.Request.QueryString = new QueryString(path[query..]);
        context.Request.Host = new HostString("127.0.0.1:18449");
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        context.Connection.LocalIpAddress = IPAddress.Loopback;
        if (cookie is not null) context.Request.Headers.Cookie = cookie;
        var bytes = Encoding.UTF8.GetBytes(body ?? "");
        context.Request.ContentType = "application/json";
        context.Request.Body = new MemoryStream(bytes);
        context.Response.Body = new MemoryStream();
        await proxy.HandleAsync(context);
        var text = Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray());
        return (context.Response.StatusCode, text.StartsWith('{') ? JsonNode.Parse(text) : null, context.Response.Headers);
    }

    private static async Task<long> CreditsAsync(Setup setup, long persona) =>
        await setup.Runtime.Game.UnitOfWork.RunReadAsync(0, work => work.ScalarAsync<long>(
            "SELECT credits FROM ultimateteam.clubs WHERE persona_id=@persona", ("persona", persona)), CancellationToken.None);

    [Fact]
    public async Task TheOwnersPanelChangesAnAccountOnTheHostWhereItIsPlayed()
    {
        var (setup, _) = await CreateAdminAsync();
        using (setup)
        {
            var persona = await AccountClubAsync(setup, "kxyn");
            using var ownerKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var route = new OwnerRemoteAdmin(OwnerRemoteAdmin.PublicKey(Convert.ToBase64String(ownerKey.ExportSubjectPublicKeyInfo())));
            using var host = HostClient(route, setup.Panel);
            var proxy = new RemotePanelProxy(host, ownerKey, new PanelAdmins(""));

            // The owner signs in on his own PC first; nothing reaches the host before that.
            Assert.Equal(401, (await ViaProxy(proxy, "GET", "/panel/api/players")).Status);
            Assert.Equal(401, (await ViaProxy(proxy, "POST", "/panel/api/login", Login("kevin", "wrong password"))).Status);
            var login = await ViaProxy(proxy, "POST", "/panel/api/login", Login("kevin", OwnerPassword));
            Assert.Equal(200, login.Status);
            var cookie = CookieOf(login.Headers)!;

            var players = await ViaProxy(proxy, "GET", "/panel/api/players", cookie: cookie);
            Assert.Equal(200, players.Status);
            Assert.Contains(players.Json!["players"]!.AsArray(), player => player!["id"]!.GetValue<long>() == persona);
            var changed = await ViaProxy(proxy, "PATCH", $"/panel/api/players/{persona}", new JsonObject { ["coins"] = 1_000_000 }.ToJsonString(), cookie);
            Assert.True(changed.Status == 200, changed.Json?.ToJsonString());
            Assert.Equal(1_000_000, await CreditsAsync(setup, persona));

            // Audited on the host as the owner's remote change, with the address it came from.
            var audit = File.ReadAllLines(Path.Combine(_logs, "panel-audit.jsonl")).Select(line => JsonNode.Parse(line)!).Last();
            Assert.Equal(OwnerRemoteAdmin.RemoteName, audit["admin"]!.GetValue<string>());
            Assert.Equal(OwnerAddress.ToString(), audit["remote"]!.GetValue<string>());
            Assert.StartsWith($"PATCH /panel/api/players/{persona}", audit["action"]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task OnlyFreshOwnerSignedRequestsForThisServerRun()
    {
        var (setup, _) = await CreateAdminAsync();
        using (setup)
        {
            var persona = await AccountClubAsync(setup, "kxyn");
            var before = await CreditsAsync(setup, persona);
            using var ownerKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            using var otherKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var route = new OwnerRemoteAdmin(OwnerRemoteAdmin.PublicKey(Convert.ToBase64String(ownerKey.ExportSubjectPublicKeyInfo())));
            using var host = HostClient(route, setup.Panel);
            var body = Encoding.UTF8.GetBytes(new JsonObject { ["coins"] = 5 }.ToJsonString());
            var path = $"/panel/api/players/{persona}";
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

            async Task<int> SendSigned(ECDsa? key, string server, long time, string nonce, string method = "PATCH", string? signedPath = null, string sentPath = "")
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, "antirevival/v1/admin") { Content = new ByteArrayContent(body) };
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                var target = sentPath.Length > 0 ? sentPath : path;
                request.Headers.Add(OwnerRemoteAdmin.ServerHeader, server);
                request.Headers.Add(OwnerRemoteAdmin.TimeHeader, time.ToString(CultureInfo.InvariantCulture));
                request.Headers.Add(OwnerRemoteAdmin.NonceHeader, nonce);
                request.Headers.Add(OwnerRemoteAdmin.MethodHeader, method);
                request.Headers.Add(OwnerRemoteAdmin.PathHeader, target);
                if (key is not null)
                    request.Headers.Add(OwnerRemoteAdmin.SignatureHeader, Convert.ToBase64String(
                        key.SignData(OwnerRemoteAdmin.Canonical(server, time, nonce, method, signedPath ?? target, body), HashAlgorithmName.SHA256)));
                using var reply = await host.SendAsync(request);
                return (int)reply.StatusCode;
            }
            string Nonce() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

            Assert.Equal(401, await SendSigned(null, route.ServerId, now, Nonce()));                          // unsigned
            Assert.Equal(401, await SendSigned(otherKey, route.ServerId, now, Nonce()));                      // signed by someone else
            Assert.Equal(401, await SendSigned(ownerKey, route.ServerId, now, Nonce(), signedPath: "/panel/api/players/1"));   // changed after signing
            Assert.Equal(OwnerRemoteAdmin.MisdirectedStatus, await SendSigned(ownerKey, "another-server", now, Nonce()));    // for another server
            Assert.Equal(401, await SendSigned(ownerKey, route.ServerId, now - 600, Nonce()));                // too old
            Assert.Equal(400, await SendSigned(ownerKey, route.ServerId, now, Nonce(), "POST", sentPath: "/panel/api/login"));
            Assert.Equal(before, await CreditsAsync(setup, persona));

            var once = Nonce();
            Assert.Equal(200, await SendSigned(ownerKey, route.ServerId, now, once));
            Assert.Equal(5, await CreditsAsync(setup, persona));
            Assert.Equal(401, await SendSigned(ownerKey, route.ServerId, now, once));                         // replayed

            // A host without its panel answers, but changes nothing.
            using var bare = HostClient(route, null);
            using var request = new HttpRequestMessage(HttpMethod.Get, "antirevival/v1/admin/hello");
            var hello = JsonNode.Parse(await (await bare.SendAsync(request)).Content.ReadAsStringAsync())!;
            Assert.Equal(route.ServerId, hello["server"]!.GetValue<string>());
            Assert.False(hello["panel"]!.GetValue<bool>());
        }
    }

    [Fact]
    public void TheShippedServerHoldsOnlyTheOwnersPublicKey()
    {
        var bytes = File.ReadAllBytes(typeof(OwnerRemoteAdmin).Assembly.Location);
        // Every P-256 private key in PKCS#8 starts with this; on the owner's PC also look for the owner's key itself.
        var secrets = new List<string> { "MIGHAgEAMBMGByqGSM49AgEGCCqGSM49AwEHBG0wawIBAQQg" };
        if (File.Exists(RemotePanelProxy.DefaultKeyPath))
            secrets.Add(string.Concat(File.ReadAllLines(RemotePanelProxy.DefaultKeyPath).Where(line => !line.StartsWith("-----", StringComparison.Ordinal)))[48..80]);
        foreach (var secret in secrets)
        {
            Assert.Equal(-1, bytes.AsSpan().IndexOf(Encoding.Unicode.GetBytes(secret)));
            Assert.Equal(-1, bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(secret)));
        }
        // The key the server checks with is a public key.
        using var embedded = OwnerRemoteAdmin.PublicKey(OwnerRemoteAdmin.OwnerPublicKey);
        Assert.ThrowsAny<CryptographicException>(() => embedded.ExportECPrivateKey());
    }
}
