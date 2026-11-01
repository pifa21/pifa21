using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AntiRevival.Launcher;

/// <summary>
/// Which running launcher owns which shared resource. Several launchers may run on one PC (a host and a same-PC guest),
/// and some resources are PC-wide: the hosts-file routing, the router (UPnP) mappings, the FIFA 21 host and the FIFA 21
/// game processes. Each launcher writes only its own file (<c>&lt;id&gt;.json</c>: process id, start time, the resources it
/// holds), so launchers never overwrite each other. A launcher cleans up a shared resource only when no other live
/// launcher holds it. An instance id is the process id plus its start time, so a reused process id is never mistaken for
/// a launcher that has exited; files of exited launchers are ignored and removed.
/// </summary>
internal sealed class InstanceRegistry
{
    // Resource names.
    public const string HostsFifa20 = "hosts:fifa20";
    public const string HostsFifa21 = "hosts:fifa21";
    public const string UpnpFifa20 = "upnp:fifa20";
    public const string UpnpFifa21 = "upnp:fifa21";
    public const string Fifa21Host = "fifa21:host";
    /// <summary>A FIFA 21 game process this launcher started (any role): <c>fifa21:game:&lt;pid&gt;</c>.</summary>
    public const string Fifa21GamePrefix = "fifa21:game:";
    /// <summary>A FIFA 21 game started by a same-PC guest launcher: <c>fifa21:same-pc-game:&lt;pid&gt;</c>.</summary>
    public const string Fifa21SamePcGamePrefix = "fifa21:same-pc-game:";

    private static readonly Lazy<InstanceRegistry> current = new(() =>
    {
        using Process self = Process.GetCurrentProcess();
        return new InstanceRegistry(Path.Combine(AppPaths.Root, "instances"), IdOf(self.Id, self.StartTime), IsProcessAlive);
    });

    /// <summary>This launcher's registry.</summary>
    public static InstanceRegistry Current => current.Value;

    private readonly string directory;
    private readonly Func<string, bool> isAlive;
    private readonly object gate = new();
    private readonly SortedSet<string> claims = new(StringComparer.Ordinal);

    public InstanceRegistry(string directory, string id, Func<string, bool> isAlive)
    {
        this.directory = directory;
        Id = id;
        this.isAlive = isAlive;
    }

    public string Id { get; }

    /// <summary>A short label for logs ("launcher 12345").</summary>
    public string Label => "launcher " + Id.Split('-')[0];

    public static string IdOf(int pid, DateTime start) => $"{pid}-{start.ToUniversalTime().Ticks}";

    /// <summary>True while the process with this instance id (same pid and same start time) runs.</summary>
    public static bool IsProcessAlive(string id)
    {
        string[] parts = id.Split('-');
        if (parts.Length != 2 || !int.TryParse(parts[0], out int pid) || !long.TryParse(parts[1], out long ticks)) return false;
        try
        {
            using Process process = Process.GetProcessById(pid);
            return !process.HasExited && process.StartTime.ToUniversalTime().Ticks == ticks;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
    }

    private string FileOf(string id) => Path.Combine(directory, id + ".json");

    public void Claim(string resource)
    {
        lock (gate) { if (claims.Add(resource)) Write(); }
    }

    public void Release(string resource)
    {
        lock (gate) { if (claims.Remove(resource)) Write(); }
    }

    public void ReleaseWhere(Func<string, bool> match)
    {
        lock (gate) { if (claims.RemoveWhere(resource => match(resource)) > 0) Write(); }
    }

    public bool Holds(string resource) { lock (gate) return claims.Contains(resource); }

    /// <summary>Launcher exit: this launcher holds nothing any more.</summary>
    public void ReleaseAll()
    {
        lock (gate)
        {
            claims.Clear();
            try { File.Delete(FileOf(Id)); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private void Write()
    {
        Directory.CreateDirectory(directory);
        var body = new JsonObject { ["id"] = Id, ["claims"] = new JsonArray(claims.Select(c => (JsonNode)c).ToArray()) };
        string path = FileOf(Id), temporary = path + ".tmp";
        File.WriteAllText(temporary, body.ToJsonString());
        File.Move(temporary, path, overwrite: true);
    }

    /// <summary>Other live launchers and what they hold (files of exited launchers are removed).</summary>
    public IReadOnlyList<(string Id, IReadOnlyList<string> Claims)> Others()
    {
        var result = new List<(string, IReadOnlyList<string>)>();
        if (!Directory.Exists(directory)) return result;
        foreach (string file in Directory.EnumerateFiles(directory, "*.json"))
        {
            string id = Path.GetFileNameWithoutExtension(file);
            if (id == Id) continue;
            if (!isAlive(id))
            {
                try { File.Delete(file); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                continue;
            }
            try
            {
                var items = (JsonNode.Parse(File.ReadAllText(file))?["claims"] as JsonArray ?? [])
                    .Select(node => node?.GetValue<string>() ?? "").Where(text => text.Length > 0).ToList();
                result.Add((id, items));
            }
            catch (Exception error) when (error is IOException or JsonException or InvalidOperationException or UnauthorizedAccessException) { }
        }
        return result;
    }

    /// <summary>The other live launcher holding <paramref name="resource"/>, or null.</summary>
    public string? OtherHolder(string resource) => Others().FirstOrDefault(other => other.Claims.Contains(resource)).Id;

    public bool OthersHold(string resource) => OtherHolder(resource) is not null;

    /// <summary>Process ids other live launchers hold under <paramref name="prefix"/> (for example their FIFA 21 games).</summary>
    public HashSet<int> OthersPids(string prefix) => Others().SelectMany(other => other.Claims)
        .Where(claim => claim.StartsWith(prefix, StringComparison.Ordinal))
        .Select(claim => int.TryParse(claim[prefix.Length..], out int pid) ? pid : 0).Where(pid => pid > 0).ToHashSet();

    /// <summary>
    /// Whether router mappings recorded in a game's settings (<c>upnpMappings</c>, owner <c>upnpOwner</c>) belong to another
    /// launcher that is still running: those are its live session's mappings and are never removed. A record without an
    /// owner comes from a build before ownership was recorded; it is left alone while another launcher holds that game's
    /// router mappings (<paramref name="resource"/>).
    /// </summary>
    public bool MappingsOwnedByOtherLive(JsonObject settings, string resource) =>
        settings["upnpOwner"]?.GetValue<string>() is { Length: > 0 } owner ? IsOtherLive(owner) : OthersHold(resource);

    /// <summary>True when <paramref name="ownerId"/> names another launcher that is still running.</summary>
    public bool IsOtherLive(string? ownerId) => ownerId is { Length: > 0 } && ownerId != Id && isAlive(ownerId);
}
