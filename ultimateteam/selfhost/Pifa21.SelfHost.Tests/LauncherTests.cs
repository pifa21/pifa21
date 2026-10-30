using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Pifa21.SelfHost.Launcher;
using Pifa21.SelfHost.Signer;
using Pifa21.UltimateTeam.Core.Config;
using Pifa21.UltimateTeam.Core.Sessions;
using Pifa21.UltimateTeam.Server.Access;
using Pifa21.UltimateTeam.Server.Http;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Pifa21.SelfHost.Tests;

public sealed class LauncherTests : IDisposable
{
    private const string Issuer = "https://play.example.test/signer";
    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    /// <summary>
    /// The whole launch over the real server endpoint: health, install manifest and zip, trust anchors, the signer's proof
    /// and POST /client/launch, ending in the game code the server's own NativeSessions issued for that player.
    /// </summary>
    [Fact]
    public async Task LaunchesAgainstTheRealClientApi()
    {
        var server = CreateServer(out var sessions, out var playerKey);
        using var api = new ServerApi(new Uri("https://play.example.test"), new Uri("https://play.example.test/signer/"), server);

        var health = await api.HealthAsync(null, null, CancellationToken.None);
        Assert.True(health.Playable, health.Refusal);
        Assert.Equal("203.0.113.7", health.GameAddress);

        var manifest = await api.InstallManifestAsync(CancellationToken.None);
        var install = await PackInstaller.EnsurePackAsync(api, manifest, Path.Combine(_root.Path, "client"), _ => { }, CancellationToken.None);
        Assert.True(File.Exists(Path.Combine(install, "runtime.json")));
        var anchors = await PackInstaller.SyncTrustAnchorsAsync(api, install, CancellationToken.None);
        Assert.True(File.Exists(Path.Combine(anchors, "local-gos2015-modulus.bin")));

        var proof = await api.LaunchProofAsync(playerKey, CancellationToken.None);
        Assert.Equal("123456789012345678", proof.DiscordId);
        var grant = await api.LaunchAsync(proof, "26100.4652", health.GameAddress, CancellationToken.None);

        Assert.Matches("^[0-9a-f]{40}$", grant.Code);
        Assert.Equal("203.0.113.7", grant.GameAddress);
        Assert.Equal(PlayerIdentity.Of("123456789012345678"), sessions.PlayerForCode(grant.Code));
        // The proof was used: replaying it is refused by the server.
        await Assert.ThrowsAsync<LaunchRefusedException>(() => api.LaunchAsync(proof, null, health.GameAddress, CancellationToken.None));
    }

    [Fact]
    public async Task AWrongPlayerKeyIsRefusedBeforeTheServerIsAsked()
    {
        var server = CreateServer(out _, out _);
        using var api = new ServerApi(new Uri("https://play.example.test"), new Uri("https://play.example.test/signer/"), server);
        // KeyRejectedException, so the window can tell the player to ask for a new key.
        var error = await Assert.ThrowsAsync<KeyRejectedException>(() => api.LaunchProofAsync("a21_" + new string('x', 43), CancellationToken.None));
        Assert.Contains("player key", error.Message);
    }

    [Theory]
    [InlineData("FIFA 21", true)]
    [InlineData("EA SPORTS™ FIFA 21", true)]
    [InlineData(" FIFA 21 ", true)]
    [InlineData("FIFA 20", false)]
    [InlineData("FIFA 21 Trial", false)]
    [InlineData("PIFA 21", false)]
    [InlineData(null, false)]
    public void TheGameIsRecognisedByItsUninstallName(string? name, bool fifa21) =>
        Assert.Equal(fifa21, GameLocator.IsFifa21(name));

    [Fact]
    public void SteamLibrariesAreReadFromLibraryFoldersVdf()
    {
        const string vdf = """
            "libraryfolders"
            {
                "0"
                {
                    "path"		"C:\\Program Files (x86)\\Steam"
                    "apps" { "1313860" "0" }
                }
                "1"
                {
                    "path"		"D:\\SteamLibrary"
                }
            }
            """;
        Assert.Equal([@"C:\Program Files (x86)\Steam", @"D:\SteamLibrary"], GameLocator.SteamLibraries(vdf));
        Assert.Empty(GameLocator.SteamLibraries("not a vdf"));
    }

    [Fact]
    public void ALauncherWithoutABuiltInServerStillAsksForOne()
    {
        // The test host carries no PifaDefaultServer, so nothing is assumed and a saved server is kept as it was.
        Assert.Null(LauncherConfig.DefaultServer);
        var home = Environment.GetEnvironmentVariable("PIFA21_SELFHOST_HOME");
        Environment.SetEnvironmentVariable("PIFA21_SELFHOST_HOME", Path.Combine(_root.Path, "home"));
        try
        {
            Assert.Null(LauncherConfig.Load().Server);
            new LauncherConfig { Server = "https://play.example.test" }.Save();
            Assert.Equal("https://play.example.test", LauncherConfig.Load().Server);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PIFA21_SELFHOST_HOME", home);
        }
    }

    [Fact]
    public async Task ASecondRunReusesTheInstalledPack()
    {
        var server = CreateServer(out _, out _);
        using var api = new ServerApi(new Uri("https://play.example.test"), new Uri("https://play.example.test/signer/"), server);
        var manifest = await api.InstallManifestAsync(CancellationToken.None);
        var root = Path.Combine(_root.Path, "client");
        var messages = new List<string>();
        var first = await PackInstaller.EnsurePackAsync(api, manifest, root, messages.Add, CancellationToken.None);
        var second = await PackInstaller.EnsurePackAsync(api, manifest, root, messages.Add, CancellationToken.None);
        Assert.Equal(first, second);
        Assert.Single(messages);
    }

    [Fact]
    public void ThePacksRuntimeJsonPassesTheSharedLauncherRules()
    {
        var install = Path.Combine(_root.Path, "runtime-test");
        using var runtime = JsonDocument.Parse(File.ReadAllBytes(PackRuntimeJson()));
        var values = new Dictionary<string, string>
        {
            ["install"] = install, ["game"] = "/games/FIFA 21/FIFA21.exe", ["gameAddress"] = "203.0.113.7", ["logs"] = "/logs",
        };
        var plan = RuntimePlanReader.Read(install, runtime.RootElement, values, "/windows");

        Assert.EndsWith("powershell.exe", plan.Start.File);
        Assert.True(plan.Start.SendsCode);
        Assert.Equal(300, plan.Start.TimeoutSeconds);
        Assert.Contains("203.0.113.7", plan.Start.Arguments);
        Assert.Contains("-Cleanup", plan.Cleanup!.Arguments);
        Assert.False(plan.Cleanup.SendsCode);
    }

    [Theory]
    [InlineData("""{"schema":1,"command":{"file":"powershell.exe","args":["-Command","evil"]}}""")]
    [InlineData("""{"schema":1,"command":{"file":"powershell.exe","args":["-File","{install}\\..\\x.ps1"]}}""")]
    [InlineData("""{"schema":1,"command":{"file":"powershell.exe","args":["-File","{install}\\a.ps1","{secret}"]}}""")]
    [InlineData("""{"schema":1,"command":{"file":"C:\\Windows\\cmd.exe","args":[]}}""")]
    [InlineData("""{"schema":1,"command":{"file":"powershell.exe","args":["-File","{install}\\a.ps1"],"stdin":"file"}}""")]
    [InlineData("""{"schema":2,"command":{"file":"powershell.exe","args":["-File","{install}\\a.ps1"]}}""")]
    public void RuntimeJsonOutsideTheRulesIsRefused(string json)
    {
        using var runtime = JsonDocument.Parse(json);
        var install = Path.Combine(_root.Path, "runtime-test");
        var values = new Dictionary<string, string> { ["install"] = install, ["game"] = "g", ["gameAddress"] = "1.2.3.4", ["logs"] = "l" };
        Assert.Throws<ContractException>(() => RuntimePlanReader.Read(install, runtime.RootElement, values, "/windows"));
    }

    [Fact]
    public void AZipEntryEscapingThePackIsRefused()
    {
        var zip = Path.Combine(_root.Path, "evil.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            using var writer = new StreamWriter(archive.CreateEntry("../outside.txt").Open());
            writer.Write("x");
        }
        Assert.Throws<ContractException>(() => PackInstaller.ExtractSafely(zip, Path.Combine(_root.Path, "pack")));
        Assert.False(File.Exists(Path.Combine(_root.Path, "outside.txt")));
    }

    [Theory]
    [InlineData("""{"blaze":true,"redirector":true,"ut":true,"trustAnchors":true,"gameAddress":"1.2.3.4","maintenance":{"enabled":false,"reason":""}}""", true)]
    [InlineData("""{"blaze":true,"redirector":true,"ut":true,"trustAnchors":true,"gameAddress":"1.2.3.4","maintenance":{"enabled":true,"reason":"","message":"Back soon"}}""", false)]
    [InlineData("""{"blaze":true,"redirector":true,"ut":true,"trustAnchors":true,"gameAddress":"1.2.3.4","maintenance":{"enabled":true,"bypass":true,"reason":""}}""", true)]
    [InlineData("""{"blaze":true,"redirector":true,"ut":true,"trustAnchors":true,"gameAddress":"1.2.3.4","maintenance":{"enabled":true,"reason":"not_configured"}}""", false)]
    [InlineData("""{"blaze":true,"redirector":false,"ut":true,"trustAnchors":true,"gameAddress":"1.2.3.4","maintenance":{}}""", false)]
    [InlineData("""{"blaze":true,"redirector":true,"ut":true,"trustAnchors":false,"gameAddress":"1.2.3.4","maintenance":{}}""", false)]
    [InlineData("""{"blaze":true,"redirector":true,"ut":true,"trustAnchors":true,"gameAddress":"::1","maintenance":{}}""", false)]
    public void HealthGatesPlayLikeTheSharedLauncher(string json, bool playable)
    {
        using var document = JsonDocument.Parse(json);
        Assert.Equal(playable, ClientContract.ParseHealth(document.RootElement).Playable);
    }

    [Fact]
    public void PlainHttpIsOnlyAllowedToThisPc()
    {
        Assert.Throws<ContractException>(() => ServerApi.RequireSecure(new Uri("http://play.example.test")));
        Assert.NotNull(ServerApi.RequireSecure(new Uri("http://127.0.0.1:18447")));
    }

    /// <summary>The real ClientApiEndpoint (ES256, no Discord roles) and the real signer endpoint behind one handler.</summary>
    private RoutingHandler CreateServer(out NativeSessions sessions, out string playerKey)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var verifier = new LaunchAssertionVerifier(key.ExportSubjectPublicKeyInfoPem(), Issuer);
        sessions = new NativeSessions(new NativeAuthSettings(900, 7200));
        var issuer = new LaunchIssuer(verifier, sessions, PlayerAccess.InMemory(), new DiscordRoles(null), new PlayerPresence(),
            playerNamesPath: Path.Combine(_root.Path, "state", "player-names.json"));
        var settings = new LauncherApiSettings("PIFA 21 test", 3, 600, "Maintenance.", "Full.", "Blocked.", "No role.", "Roles down.", "Not configured.");
        var certificates = Path.Combine(_root.Path, "certs");
        // Synthetic public files at the server's own trust anchor paths (both moduli and both CA certificates).
        foreach (var (source, name) in Pifa21.UltimateTeam.Server.Tools.CertificateGenerator.TrustAnchorFiles(certificates))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(source)!);
            File.WriteAllBytes(source, name.EndsWith(".pem") ? Encoding.ASCII.GetBytes("-----BEGIN CERTIFICATE-----\nAA==\n-----END CERTIFICATE-----\n") : RandomNumberGenerator.GetBytes(256));
        }
        var endpoint = new ClientApiEndpoint(issuer, null, new ClientApiOptions(settings, "203.0.113.7", certificates, BuildInstall(), null));

        var store = new PlayerKeyStore(Path.Combine(_root.Path, "signer", "players.json"));
        playerKey = store.Add("123456789012345678", "Synthetic Player");
        var proofs = new LaunchProofEndpoint(store, new LaunchProofSigner(ECDsa.Create(key.ExportParameters(true)), Issuer));
        return new RoutingHandler(endpoint, proofs);
    }

    /// <summary>A client install folder the way the Dockerfile builds it: manifest.json and a versioned zip.</summary>
    private string BuildInstall()
    {
        var folder = Path.Combine(_root.Path, "install");
        Directory.CreateDirectory(folder);
        var zip = Path.Combine(folder, "pifa21-client-test.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            archive.CreateEntryFromFile(PackRuntimeJson(), "runtime.json");
            using var script = new StreamWriter(archive.CreateEntry("Start-PIFA21.ps1").Open());
            script.Write("# synthetic");
        }
        var bytes = File.ReadAllBytes(zip);
        File.WriteAllText(Path.Combine(folder, "manifest.json"), JsonSerializer.Serialize(new
        {
            schema = 1,
            version = "test",
            files = new[] { new { name = Path.GetFileName(zip), size = bytes.Length, sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), kind = "runtime" } },
        }));
        return folder;
    }

    private static string PackRuntimeJson()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "client-pack", "runtime.json");
            if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException("ultimateteam/client-pack/runtime.json not found above the test output.");
    }

    /// <summary>Hands /signer/* to the signer endpoint and everything else to the server's ClientApiEndpoint.</summary>
    private sealed class RoutingHandler(ClientApiEndpoint client, LaunchProofEndpoint proofs) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.StartsWith("/signer/", StringComparison.Ordinal))
            {
                var (status, body, _) = proofs.Handle(request.Headers.Authorization?.ToString());
                return new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
            }
            var context = new DefaultHttpContext();
            context.Request.Method = request.Method.Method;
            context.Request.Path = path;
            context.Request.QueryString = new QueryString(request.RequestUri.Query);
            context.Connection.RemoteIpAddress = IPAddress.Loopback;
            if (request.Content is not null)
            {
                context.Request.ContentType = request.Content.Headers.ContentType?.ToString();
                context.Request.Body = new MemoryStream(await request.Content.ReadAsByteArrayAsync(cancel));
            }
            foreach (var header in request.Headers) context.Request.Headers[header.Key] = header.Value.ToArray();
            var output = new MemoryStream();
            context.Response.Body = output;
            await client.HandleAsync(context);
            var response = new HttpResponseMessage((HttpStatusCode)context.Response.StatusCode) { Content = new ByteArrayContent(output.ToArray()) };
            if (context.Response.Headers.RetryAfter.Count > 0) response.Headers.TryAddWithoutValidation("Retry-After", context.Response.Headers.RetryAfter.ToString());
            return response;
        }
    }
}
