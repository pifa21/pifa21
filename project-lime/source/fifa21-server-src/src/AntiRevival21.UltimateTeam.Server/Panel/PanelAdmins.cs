using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Aurora21.UltimateTeam.Server.Panel;

/// <summary>What an administrator may do: <c>admin</c> reads and changes, <c>viewer</c> only reads.</summary>
public enum PanelRole { Admin, Viewer }

/// <summary>A signed-in administrator.</summary>
public sealed record PanelSession(string Name, PanelRole Role, DateTimeOffset Expires, string Version = "");

/// <summary>
/// The operator panel's administrator (Anti Revival, owner 2026-10-17): exactly one account, <c>kevin</c>, with role
/// <c>admin</c>, built into the server. Its password is stored here only as a PBKDF2-SHA256 hash (random salt, 210 000
/// iterations), never in plain text. Every <c>/panel/api</c> call needs this administrator signed in (the server checks it;
/// the launcher only opens the page), any administrators file on any PC is ignored, and no other administrator can be
/// added, changed or removed (<see cref="Set"/> and <see cref="Remove"/> refuse). Sessions live in memory (a restart signs
/// out) as a random 256-bit token in an HttpOnly, SameSite=Strict cookie, valid 12 hours. Five failed sign-ins lock sign-in
/// for 60 seconds. The panel listens on the host PC's loopback only.
/// </summary>
public sealed partial class PanelAdmins(string file, string? ownerFile = null)
{
    public const string CookieName = "aurora21_panel";
    private const int Iterations = 210_000;
    private static readonly TimeSpan SessionLifetime = TimeSpan.FromHours(12);
    private static readonly TimeSpan Lockout = TimeSpan.FromSeconds(60);
    private const int FailuresBeforeLockout = 5;

    /// <summary>The only administrator.</summary>
    public const string OwnerName = "kevin";
    private static readonly byte[] OwnerSalt = Convert.FromBase64String("OUNbB0UlugTjGH8Ro+KKdg==");
    private static readonly byte[] OwnerHash = Convert.FromBase64String("Rxct86J0f9a/KCEw2uya5JrY8/bW/jnVKgkg6Vd3xdE=");
    private const string OwnerVersion = "owner-1";
    private const string FixedMessage = "The Admin Panel has one administrator, kevin; no other administrator can be added, changed or removed.";

    private readonly ConcurrentDictionary<string, PanelSession> _sessions = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private int _failures;
    private DateTimeOffset _lockedUntil = DateTimeOffset.MinValue;

    /// <summary>The administrators file the server was given; ignored (kept so the command line stays the same).</summary>
    public string File { get; } = file;

    /// <summary>
    /// The owner's sign-in (owner, 2026-11-02: change the name and password from Anti Revival Tools): the file named by
    /// ANTIREVIVAL_PANEL_OWNER, {"name", "salt", "hash"} (base64, PBKDF2-SHA256, 210 000 rounds, shared with the FIFA 20
    /// panel), read at every sign-in so a change applies at once; the built-in kevin when it is absent or invalid. Its
    /// version changes with the hash, so sessions of an old password end.
    /// </summary>
    private (string Name, byte[] Salt, byte[] Hash, string Version) Owner()
    {
        try
        {
            if ((ownerFile ?? Environment.GetEnvironmentVariable("ANTIREVIVAL_PANEL_OWNER")) is { Length: > 0 } path && System.IO.File.Exists(path)
                && System.Text.Json.Nodes.JsonNode.Parse(System.IO.File.ReadAllText(path)) is System.Text.Json.Nodes.JsonObject owner
                && owner["name"]?.GetValue<string>() is { } name && NameRule().IsMatch(name)
                && Convert.FromBase64String(owner["salt"]?.GetValue<string>() ?? "") is { Length: >= 16 } salt
                && Convert.FromBase64String(owner["hash"]?.GetValue<string>() ?? "") is { Length: 32 } hash)
                return (name, salt, hash, "owner-" + Convert.ToHexString(hash.AsSpan(0, 6)));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException
                                         or FormatException or InvalidOperationException) { }
        return (OwnerName, OwnerSalt, OwnerHash, OwnerVersion);
    }

    [GeneratedRegex("^[A-Za-z0-9_.-]{3,32}$")]
    public static partial Regex NameRule();

    public static PanelRole ParseRole(string? role) => role?.Trim().ToLowerInvariant() switch
    {
        "admin" or null or "" => PanelRole.Admin,
        "viewer" => PanelRole.Viewer,
        _ => throw new ArgumentException("The role must be admin or viewer."),
    };

    public static string RoleName(PanelRole role) => role == PanelRole.Admin ? "admin" : "viewer";

    /// <summary>The administrators: kevin only.</summary>
    public IReadOnlyList<(string Name, PanelRole Role)> List() => [(Owner().Name, PanelRole.Admin)];

    public bool HasAccounts => true;

    /// <summary>Refused: the administrator is fixed.</summary>
    public void Set(string name, string password, PanelRole role) => throw new ArgumentException(FixedMessage);

    /// <summary>Refused: the administrator is fixed.</summary>
    public bool Remove(string name) => throw new ArgumentException(FixedMessage);

    public sealed record SignInResult(PanelSession? Session, string? Token, string? Error, int RetryAfterSeconds = 0);

    /// <summary>Checks the name and password (constant-time hash comparison) and opens a session.</summary>
    public SignInResult SignIn(string? name, string? password, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (now < _lockedUntil)
                return new(null, null, "Too many failed sign-ins. Wait a minute, then try again.", (int)Math.Ceiling((_lockedUntil - now).TotalSeconds));
        }
        // The hash is always computed, so a wrong name takes as long as a wrong password.
        var owner = Owner();
        var actual = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password ?? ""), owner.Salt, Iterations, HashAlgorithmName.SHA256, owner.Hash.Length);
        var ok = CryptographicOperations.FixedTimeEquals(actual, owner.Hash) & string.Equals(name?.Trim(), owner.Name, StringComparison.OrdinalIgnoreCase)
            & password is not null;
        lock (_gate)
        {
            if (!ok)
            {
                if (++_failures >= FailuresBeforeLockout) { _failures = 0; _lockedUntil = now + Lockout; }
                return new(null, null, "Wrong administrator name or password.");
            }
            _failures = 0;
        }
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var session = new PanelSession(owner.Name, PanelRole.Admin, now + SessionLifetime, owner.Version);
        _sessions[token] = session;
        return new(session, token, null);
    }

    /// <summary>The live session for a cookie token, or null (expired sessions are dropped).</summary>
    public PanelSession? Find(string? token, DateTimeOffset now)
    {
        if (string.IsNullOrEmpty(token) || !_sessions.TryGetValue(token, out var session)) return null;
        var owner = Owner();
        if (session.Expires <= now || session.Name != owner.Name || session.Version != owner.Version)
        {
            _sessions.TryRemove(token, out _);
            return null;
        }
        return session;
    }

    public void SignOut(string? token)
    {
        if (!string.IsNullOrEmpty(token)) _sessions.TryRemove(token, out _);
    }
}
