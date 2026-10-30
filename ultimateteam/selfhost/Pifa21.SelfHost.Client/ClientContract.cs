using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Pifa21.SelfHost.Launcher;

/// <summary>One file a manifest names, already validated.</summary>
public sealed record ManifestFile(string Name, long Size, string Sha256);

/// <summary>The install manifest's runtime zip and version.</summary>
public sealed record InstallManifest(string Version, ManifestFile Runtime);

/// <summary>What /client/health said, reduced to what Play needs.</summary>
public sealed record HealthReport(bool Playable, string? Refusal, string? GameAddress, string? InstallVersion, int Players, string? ServerName);

/// <summary>
/// The rules the shared PIFA launcher applies to the server's replies and the client pack (ultimateteam/
/// pifa15-launcher-handoff.md, "What the PIFA launcher enforces"). The same rules here keep a pack that works with
/// this launcher working with that one. Every parser returns null or throws <see cref="ContractException"/> on a reply
/// outside the rules; nothing is repaired or guessed.
/// </summary>
public static partial class ClientContract
{
    public const long MaximumZipBytes = 1L << 30;
    public const long MaximumTrustAnchorBytes = 64 * 1024;
    public static readonly string[] RequiredTrustAnchors = ["local-gos2015-modulus.bin", "local-gs2019-modulus.bin"];
    private static readonly string[] TrustAnchorExtensions = [".bin", ".pem", ".crt", ".cer"];

    [GeneratedRegex("^[A-Za-z0-9._-]{1,64}$")] private static partial Regex VersionPattern();
    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$")] private static partial Regex FileNamePattern();
    [GeneratedRegex("^[0-9a-f]{64}$")] private static partial Regex Sha256Pattern();
    [GeneratedRegex("^[0-9a-f]{40}$")] public static partial Regex GameCodePattern();

    public static bool IsIPv4(string? text) =>
        IPAddress.TryParse(text, out var address) && address.AddressFamily == AddressFamily.InterNetwork && text!.Count(ch => ch == '.') == 3;

    public static HealthReport ParseHealth(JsonElement root)
    {
        var maintenance = root.TryGetProperty("maintenance", out var node) && node.ValueKind == JsonValueKind.Object ? node : default;
        var reason = Text(maintenance, "reason") ?? string.Empty;
        var enabled = Flag(maintenance, "enabled");
        var bypass = Flag(maintenance, "bypass");
        var message = OneLine(Text(maintenance, "message"), 300);
        var gameAddress = Text(root, "gameAddress");
        string? refusal = null;
        if (reason.Length > 0 || (enabled && !bypass)) refusal = message is { Length: > 0 } ? message : reason.Length > 0 ? reason : "maintenance";
        else if (!Flag(root, "blaze") || !Flag(root, "redirector") || !Flag(root, "ut")) refusal = "the game services are not all up";
        else if (!Flag(root, "trustAnchors")) refusal = "the server has published no trust anchors";
        else if (!IsIPv4(gameAddress)) refusal = "the server reported no IPv4 game address";
        var install = root.TryGetProperty("install", out var installNode) && installNode.ValueKind == JsonValueKind.Object
            ? Text(installNode, "version") : null;
        var players = root.TryGetProperty("players", out var count) && count.ValueKind == JsonValueKind.Number && count.TryGetInt32(out var n) ? n : 0;
        return new HealthReport(refusal is null, refusal, IsIPv4(gameAddress) ? gameAddress : null, install, players, Text(root, "server"));
    }

    public static InstallManifest ParseInstallManifest(JsonElement root)
    {
        if (!Schema1(root)) throw new ContractException("The install manifest is not schema 1.");
        var version = Text(root, "version");
        if (version is null || !VersionPattern().IsMatch(version)) throw new ContractException("The install manifest has no valid version.");
        if (!root.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array) throw new ContractException("The install manifest lists no files.");
        foreach (var file in files.EnumerateArray())
        {
            var name = Text(file, "name");
            var kind = Text(file, "kind");
            if (name is null || !name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) || (kind is not null && kind != "runtime")) continue;
            if (!FileNamePattern().IsMatch(name)) throw new ContractException("The runtime zip has an invalid name.");
            var size = file.TryGetProperty("size", out var sizeNode) && sizeNode.ValueKind == JsonValueKind.Number && sizeNode.TryGetInt64(out var bytes) ? bytes : -1;
            if (size is <= 0 or > MaximumZipBytes) throw new ContractException("The runtime zip size is missing or above 1 GiB.");
            var sha = Text(file, "sha256")?.ToLowerInvariant();
            if (sha is null || !Sha256Pattern().IsMatch(sha)) throw new ContractException("The runtime zip has no valid SHA-256.");
            return new InstallManifest(version, new ManifestFile(name, size, sha));
        }
        throw new ContractException("The install manifest names no runtime zip.");
    }

    public static IReadOnlyList<ManifestFile> ParseTrustManifest(JsonElement root)
    {
        if (!Schema1(root) || !root.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array)
            throw new ContractException("The trust anchor manifest is not schema 1 with a file list.");
        var result = new List<ManifestFile>();
        foreach (var file in files.EnumerateArray())
        {
            var name = Text(file, "name");
            if (name is null || !FileNamePattern().IsMatch(name) || !TrustAnchorExtensions.Contains(Path.GetExtension(name).ToLowerInvariant()))
                throw new ContractException("A trust anchor has an invalid name or extension.");
            var size = file.TryGetProperty("size", out var sizeNode) && sizeNode.ValueKind == JsonValueKind.Number && sizeNode.TryGetInt64(out var bytes) ? bytes : -1;
            if (size is <= 0 or > MaximumTrustAnchorBytes) throw new ContractException($"Trust anchor {name} is empty or above 64 KiB.");
            var sha = Text(file, "sha256")?.ToLowerInvariant();
            if (sha is null || !Sha256Pattern().IsMatch(sha)) throw new ContractException($"Trust anchor {name} has no valid SHA-256.");
            if (result.Any(existing => string.Equals(existing.Name, name, StringComparison.OrdinalIgnoreCase)))
                throw new ContractException($"Trust anchor {name} is listed twice.");
            result.Add(new ManifestFile(name, size, sha));
        }
        foreach (var required in RequiredTrustAnchors)
        {
            if (!result.Any(file => file.Name == required)) throw new ContractException($"The server publishes no {required}.");
        }
        return result;
    }

    public static string? Text(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    public static bool Flag(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    public static string? OneLine(string? text, int limit)
    {
        if (text is null) return null;
        var line = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return line.Length <= limit ? line : line[..limit];
    }

    private static bool Schema1(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty("schema", out var schema) && schema.ValueKind == JsonValueKind.Number &&
        schema.TryGetInt32(out var number) && number == 1;
}

public sealed class ContractException(string message) : Exception(message);
