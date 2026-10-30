using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Pifa21.SelfHost.Signer;

/// <summary>
/// Issues the launch assertion the PIFA 21 server verifies (server Http/LaunchAssertionVerifier.cs): a compact ES256
/// JWT with iss, aud = pifa21-launch, sub = the player's Discord id, iat, exp, a fresh jti, scope and an optional name.
/// The server accepts an assertion at most 120 seconds long and once only, so every launch asks for a new one.
/// </summary>
public sealed class LaunchProofSigner : IDisposable
{
    public const string Audience = "pifa21-launch";
    public const string Scope = "pifa21.launch";
    public const int MaximumLifetimeSeconds = 120;
    private readonly ECDsa _key;
    private readonly string _issuer;
    private readonly int _lifetimeSeconds;
    private readonly TimeProvider _time;
    private readonly object _gate = new();

    public LaunchProofSigner(ECDsa key, string issuer, int lifetimeSeconds = 60, TimeProvider? time = null)
    {
        if (key.KeySize != 256) throw new CryptographicException("The signing key must use P-256.");
        if (string.IsNullOrWhiteSpace(issuer) || issuer.Length > 256) throw new ArgumentException("An issuer of at most 256 characters is required.", nameof(issuer));
        if (lifetimeSeconds is < 10 or > MaximumLifetimeSeconds)
            throw new ArgumentOutOfRangeException(nameof(lifetimeSeconds), $"The lifetime must be 10 to {MaximumLifetimeSeconds} seconds.");
        _key = key;
        _issuer = issuer;
        _lifetimeSeconds = lifetimeSeconds;
        _time = time ?? TimeProvider.System;
    }

    public int LifetimeSeconds => _lifetimeSeconds;

    /// <summary>A fresh assertion for this verified player.</summary>
    public string Issue(string discordId, string? name)
    {
        if (!PlayerKeyStore.IsDiscordId(discordId)) throw new ArgumentException("The player id must be 5-32 decimal digits.", nameof(discordId));
        if (name is { Length: > 128 }) throw new ArgumentException("The name must be at most 128 characters.", nameof(name));
        var now = _time.GetUtcNow().ToUnixTimeSeconds();
        var header = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object> { ["alg"] = "ES256", ["typ"] = "JWT" });
        var claims = new Dictionary<string, object>
        {
            ["iss"] = _issuer,
            ["aud"] = Audience,
            ["sub"] = discordId,
            ["iat"] = now,
            ["exp"] = now + _lifetimeSeconds,
            ["jti"] = Base64Url(RandomNumberGenerator.GetBytes(32)),
            ["scope"] = Scope,
        };
        if (!string.IsNullOrEmpty(name)) claims["name"] = name;
        var signingInput = Base64Url(header) + "." + Base64Url(JsonSerializer.SerializeToUtf8Bytes(claims));
        byte[] signature;
        // One key serves concurrent requests; .NET does not promise an ECDsa instance is safe to share across threads.
        lock (_gate)
        {
            signature = _key.SignData(Encoding.ASCII.GetBytes(signingInput), HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        return signingInput + "." + Base64Url(signature);
    }

    /// <summary>The public key as the server's LAUNCH_ES256_PUBLIC_KEY wants it: the SPKI PEM body on one line.</summary>
    public static string PublicKeyLine(ECDsa key) => Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());

    internal static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public void Dispose() => _key.Dispose();
}
