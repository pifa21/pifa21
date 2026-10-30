using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Pifa21.SelfHost.Signer;

/// <summary>A launcher session created by a Discord sign-in: the verified account and when the session ends.</summary>
public sealed record SessionEntry(
    [property: JsonPropertyName("discordId")] string DiscordId,
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("sessionSha256")] string SessionSha256,
    [property: JsonPropertyName("created")] DateTimeOffset Created,
    [property: JsonPropertyName("expires")] DateTimeOffset Expires);

/// <summary>
/// sessions.json in the signer's data folder: the launcher sessions Discord sign-ins created. As with player keys only
/// the SHA-256 of each session key is stored. Expired sessions are dropped when the file is next written; a signed-in
/// account holds at most <see cref="MaximumPerAccount"/> sessions (the oldest go first). A malformed file is an error.
/// </summary>
public sealed class SessionStore(string path, TimeProvider? time = null)
{
    public const string KeyPrefix = "a21s_";
    public const int MaximumPerAccount = 5;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly object _gate = new();

    public SessionEntry? Find(string? presentedKey)
    {
        if (presentedKey is null || !presentedKey.StartsWith(KeyPrefix, StringComparison.Ordinal) || presentedKey.Length > 128) return null;
        var presented = SHA256.HashData(Encoding.UTF8.GetBytes(presentedKey));
        var now = _time.GetUtcNow();
        SessionEntry? match = null;
        foreach (var session in Load())
        {
            if (CryptographicOperations.FixedTimeEquals(Convert.FromHexString(session.SessionSha256), presented) && session.Expires > now) match = session;
        }
        return match;
    }

    /// <summary>A new session for a verified account; the key is returned once and only its hash is kept.</summary>
    public (string Key, SessionEntry Entry) Create(string discordId, string? name, TimeSpan lifetime)
    {
        var key = KeyPrefix + LaunchProofSigner.Base64Url(RandomNumberGenerator.GetBytes(32));
        var now = _time.GetUtcNow();
        var entry = new SessionEntry(discordId, name, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant(), now, now + lifetime);
        lock (_gate)
        {
            var sessions = Load().Where(session => session.Expires > now).ToList();
            var mine = sessions.Where(session => session.DiscordId == discordId).OrderBy(session => session.Created).ToList();
            foreach (var old in mine.Take(Math.Max(0, mine.Count - (MaximumPerAccount - 1)))) sessions.Remove(old);
            sessions.Add(entry);
            Save(sessions);
        }
        return (key, entry);
    }

    /// <summary>Ends every session of an account (remove-player does this).</summary>
    public int Revoke(string discordId)
    {
        lock (_gate)
        {
            var sessions = Load().ToList();
            var removed = sessions.RemoveAll(session => session.DiscordId == discordId);
            if (removed > 0) Save(sessions);
            return removed;
        }
    }

    public IReadOnlyList<SessionEntry> Load()
    {
        if (!File.Exists(path)) return [];
        using var document = JsonDocument.Parse(File.ReadAllBytes(path));
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("schema", out var schema) || schema.GetInt32() != 1 ||
            !root.TryGetProperty("sessions", out var list) || list.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("sessions.json must be {\"schema\": 1, \"sessions\": [...]}.");
        var sessions = list.Deserialize<List<SessionEntry>>() ?? [];
        if (sessions.Any(session => !PlayerKeyStore.IsDiscordId(session.DiscordId) || session.SessionSha256 is not { Length: 64 } hash || !hash.All(Uri.IsHexDigit)))
            throw new InvalidDataException("sessions.json holds an entry without a valid discordId and sessionSha256.");
        return sessions;
    }

    private void Save(IReadOnlyList<SessionEntry> sessions)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temporary = path + ".tmp";
        File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(new { schema = 1, sessions }, Json));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.Move(temporary, path, overwrite: true);
    }
}
