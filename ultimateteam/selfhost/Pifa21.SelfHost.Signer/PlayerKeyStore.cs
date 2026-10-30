using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Pifa21.SelfHost.Signer;

/// <summary>One player the operator added: the Discord id the assertion carries, a display name and the key's hash.</summary>
public sealed record PlayerEntry(
    [property: JsonPropertyName("discordId")] string DiscordId,
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("keySha256")] string KeySha256,
    [property: JsonPropertyName("added")] DateTimeOffset Added);

/// <summary>
/// players.json in the signer's data folder: who may ask for a launch proof. Only the SHA-256 of each personal key is
/// stored, so the file proves nothing if it leaks. The file is re-read when it changes, so add-player run in another
/// container takes effect without restarting the signer. A malformed file is an error, never silently replaced.
/// </summary>
public sealed class PlayerKeyStore(string path)
{
    public const string KeyPrefix = "a21_";
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly object _gate = new();
    // Serialises this process's read-modify-write of players.json (the admin page and serve share one store).
    private readonly object _write = new();
    private (DateTime Written, long Length, IReadOnlyList<PlayerEntry> Players)? _cached;

    public string Path => path;

    public static bool IsDiscordId(string? value) => value is { Length: >= 5 and <= 32 } && value.All(char.IsAsciiDigit);

    /// <summary>The player a presented key belongs to, or null.</summary>
    public PlayerEntry? Find(string? presentedKey)
    {
        if (presentedKey is null || !presentedKey.StartsWith(KeyPrefix, StringComparison.Ordinal) || presentedKey.Length > 128) return null;
        var presented = SHA256.HashData(Encoding.UTF8.GetBytes(presentedKey));
        PlayerEntry? match = null;
        foreach (var player in Load())
        {
            // Compare every entry in fixed time so the reply time does not depend on where a key sits in the file.
            var stored = Convert.FromHexString(player.KeySha256);
            if (CryptographicOperations.FixedTimeEquals(stored, presented)) match = player;
        }
        return match;
    }

    public IReadOnlyList<PlayerEntry> Load()
    {
        var info = new FileInfo(path);
        if (!info.Exists) return [];
        lock (_gate)
        {
            if (_cached is { } cached && cached.Written == info.LastWriteTimeUtc && cached.Length == info.Length) return cached.Players;
            var players = Parse(File.ReadAllBytes(path));
            _cached = (info.LastWriteTimeUtc, info.Length, players);
            return players;
        }
    }

    /// <summary>Adds a player and returns their new personal key. The key is shown once and never stored.</summary>
    public string Add(string discordId, string? name, TimeProvider? time = null)
    {
        if (!IsDiscordId(discordId)) throw new ArgumentException("The player id must be 5-32 decimal digits (a Discord id).");
        var clean = CleanName(name);
        lock (_write)
        {
            var players = Load().ToList();
            if (players.Any(player => player.DiscordId == discordId))
                throw new InvalidOperationException($"Player {discordId} already exists; remove them first, or issue a new key.");
            var (key, hash) = NewKey();
            players.Add(new PlayerEntry(discordId, clean, hash, (time ?? TimeProvider.System).GetUtcNow()));
            Save(players);
            return key;
        }
    }

    /// <summary>Replaces a player's key (a lost or leaked one); the old key stops working at once.</summary>
    public string ReplaceKey(string discordId)
    {
        lock (_write)
        {
            var players = Load().ToList();
            var index = players.FindIndex(player => player.DiscordId == discordId);
            if (index < 0) throw new KeyNotFoundException($"No player {discordId}.");
            var (key, hash) = NewKey();
            players[index] = players[index] with { KeySha256 = hash };
            Save(players);
            return key;
        }
    }

    /// <summary>Sets the name the launch assertion carries (the server names the club after it from the next club open).</summary>
    public void Rename(string discordId, string? name)
    {
        var clean = CleanName(name);
        lock (_write)
        {
            var players = Load().ToList();
            var index = players.FindIndex(player => player.DiscordId == discordId);
            if (index < 0) throw new KeyNotFoundException($"No player {discordId}.");
            players[index] = players[index] with { Name = clean };
            Save(players);
        }
    }

    public bool Remove(string discordId)
    {
        lock (_write)
        {
            var players = Load().ToList();
            if (players.RemoveAll(player => player.DiscordId == discordId) == 0) return false;
            Save(players);
            return true;
        }
    }

    private static string? CleanName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var trimmed = name.Trim();
        if (trimmed.Length > 128 || trimmed.Any(char.IsControl)) throw new ArgumentException("The name must be at most 128 characters, without control characters.");
        return trimmed;
    }

    private static (string Key, string Hash) NewKey()
    {
        var key = KeyPrefix + LaunchProofSigner.Base64Url(RandomNumberGenerator.GetBytes(32));
        return (key, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant());
    }

    private void Save(IReadOnlyList<PlayerEntry> players)
    {
        var folder = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path))!;
        Directory.CreateDirectory(folder);
        var temporary = path + ".tmp";
        File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(new { schema = 1, players }, Json));
        File.Move(temporary, path, overwrite: true);
        lock (_gate) _cached = null;
    }

    internal static IReadOnlyList<PlayerEntry> Parse(byte[] json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("schema", out var schema) || schema.GetInt32() != 1 ||
            !root.TryGetProperty("players", out var list) || list.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("players.json must be {\"schema\": 1, \"players\": [...]}.");
        var players = list.Deserialize<List<PlayerEntry>>() ?? [];
        foreach (var player in players)
        {
            if (!IsDiscordId(player.DiscordId) || player.KeySha256 is not { Length: 64 } hash || !hash.All(Uri.IsHexDigit))
                throw new InvalidDataException("players.json holds an entry without a valid discordId and keySha256.");
        }
        if (players.Select(player => player.DiscordId).Distinct(StringComparer.Ordinal).Count() != players.Count)
            throw new InvalidDataException("players.json lists a discordId twice.");
        return players;
    }
}
