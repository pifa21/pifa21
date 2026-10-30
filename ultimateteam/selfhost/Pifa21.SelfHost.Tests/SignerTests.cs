using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Pifa21.SelfHost.Signer;
using Pifa21.UltimateTeam.Server.Http;
using Xunit;

namespace Pifa21.SelfHost.Tests;

public sealed class SignerTests
{
    private const string Issuer = "https://play.example.test/signer";

    [Fact]
    public void ServerVerifierAcceptsIssuedAssertionOnce()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var verifier = new LaunchAssertionVerifier(PublicPem(key), Issuer);
        using var signer = new LaunchProofSigner(ECDsa.Create(key.ExportParameters(true)), Issuer);

        var assertion = signer.Issue("123456789012345678", "Test Player");
        var verified = verifier.Verify(assertion);

        Assert.NotNull(verified);
        Assert.Equal("123456789012345678", verified!.DiscordId);
        Assert.Equal("Test Player", verified.Name);
        Assert.Null(verifier.Verify(assertion));   // replay
    }

    [Fact]
    public void ServerVerifierAcceptsTheOneLinePublicKeyFormat()
    {
        // LAUNCH_ES256_PUBLIC_KEY may be the PEM body on one line; the server wraps it as here (ServeCommand.LoadLaunchVerifier).
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var line = LaunchProofSigner.PublicKeyLine(key);
        var pem = "-----BEGIN PUBLIC KEY-----\n" + string.Join('\n', line.Chunk(64).Select(part => new string(part))) + "\n-----END PUBLIC KEY-----\n";
        using var verifier = new LaunchAssertionVerifier(pem, Issuer);
        using var signer = new LaunchProofSigner(ECDsa.Create(key.ExportParameters(true)), Issuer);
        Assert.NotNull(verifier.Verify(signer.Issue("12345", null)));
    }

    [Fact]
    public void ServerVerifierRefusesOtherIssuerAndOtherKey()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var verifier = new LaunchAssertionVerifier(PublicPem(key), Issuer);
        using var wrongIssuer = new LaunchProofSigner(ECDsa.Create(key.ExportParameters(true)), "https://elsewhere.test");
        using var wrongKey = new LaunchProofSigner(ECDsa.Create(other.ExportParameters(true)), Issuer);

        Assert.Null(verifier.Verify(wrongIssuer.Issue("12345", null)));
        Assert.Null(verifier.Verify(wrongKey.Issue("12345", null)));
    }

    [Fact]
    public void ServerVerifierRefusesAnExpiredAssertion()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var verifier = new LaunchAssertionVerifier(PublicPem(key), Issuer);
        var past = new FixedTime(DateTimeOffset.UtcNow.AddMinutes(-5));
        using var signer = new LaunchProofSigner(ECDsa.Create(key.ExportParameters(true)), Issuer, 60, past);
        Assert.Null(verifier.Verify(signer.Issue("12345", null)));
    }

    [Fact]
    public void ClaimsFollowTheContract()
    {
        using var signer = new LaunchProofSigner(ECDsa.Create(ECCurve.NamedCurves.nistP256), Issuer, 90);
        var parts = signer.Issue("12345", null).Split('.');
        using var claims = JsonDocument.Parse(Decode(parts[1]));
        var root = claims.RootElement;
        Assert.Equal("pifa21-launch", root.GetProperty("aud").GetString());
        Assert.Equal("pifa21.launch", root.GetProperty("scope").GetString());
        Assert.Equal(90, root.GetProperty("exp").GetInt64() - root.GetProperty("iat").GetInt64());
        Assert.InRange(root.GetProperty("jti").GetString()!.Length, 22, 128);
        Assert.False(root.TryGetProperty("name", out _));
        Assert.Equal(64, Decode(parts[2]).Length);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(121)]
    public void LifetimeOutsideTheServerWindowIsRefused(int seconds) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new LaunchProofSigner(ECDsa.Create(ECCurve.NamedCurves.nistP256), Issuer, seconds));

    [Theory]
    [InlineData("1234")]
    [InlineData("12345a")]
    [InlineData("")]
    public void NonDiscordIdsAreRefused(string id)
    {
        using var signer = new LaunchProofSigner(ECDsa.Create(ECCurve.NamedCurves.nistP256), Issuer);
        Assert.Throws<ArgumentException>(() => signer.Issue(id, null));
    }

    [Fact]
    public void KeyStoreFindsOnlyTheIssuedKeyAndStoresOnlyItsHash()
    {
        using var folder = new TempFolder();
        var store = new PlayerKeyStore(Path.Combine(folder.Path, "players.json"));
        var key = store.Add("123456789", "Alice");

        Assert.Equal("123456789", store.Find(key)?.DiscordId);
        Assert.Null(store.Find(key + "x"));
        Assert.Null(store.Find("a21_" + new string('A', 43)));
        Assert.Null(store.Find(null));
        Assert.DoesNotContain(key, File.ReadAllText(store.Path), StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() => store.Add("123456789", null));
        Assert.True(store.Remove("123456789"));
        Assert.Null(store.Find(key));
    }

    [Fact]
    public void KeyStoreSeesChangesFromAnotherProcess()
    {
        using var folder = new TempFolder();
        var path = Path.Combine(folder.Path, "players.json");
        var serving = new PlayerKeyStore(path);
        Assert.Empty(serving.Load());
        var key = new PlayerKeyStore(path).Add("55555", null);
        Assert.Equal("55555", serving.Find(key)?.DiscordId);
    }

    [Fact]
    public void MalformedPlayersFileIsAnErrorNotAnEmptyList()
    {
        using var folder = new TempFolder();
        var path = Path.Combine(folder.Path, "players.json");
        File.WriteAllText(path, "{\"schema\":1,\"players\":[{\"discordId\":\"12\",\"keySha256\":\"00\"}]}");
        Assert.Throws<InvalidDataException>(() => new PlayerKeyStore(path).Load());
    }

    private static string PublicPem(ECDsa key) => key.ExportSubjectPublicKeyInfoPem();

    private static byte[] Decode(string text) =>
        Convert.FromBase64String(text.Replace('-', '+').Replace('_', '/') + new string('=', (4 - text.Length % 4) % 4));

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}

internal sealed class TempFolder : IDisposable
{
    public TempFolder()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "pifa21-selfhost-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public void Dispose()
    {
        try { Directory.Delete(Path, recursive: true); } catch (IOException) { }
    }
}
