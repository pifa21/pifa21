using System.IO;
using System.Net.Http;
using System.Text.Json.Nodes;

namespace AntiRevival.Launcher;

/// <summary>
/// Asks the Anti Revival server which launcher version is current (<c>http://&lt;VPS&gt;/launcher/latest.json</c>:
/// <c>{version, download, notes}</c>, served by deploy/linux/install-downloads.sh). The launcher never updates itself:
/// it tells the player to download and install the new one.
/// </summary>
internal static class UpdateCheck
{
    public sealed record Release(Version Version, string Download, string Notes);

    /// <summary>The server's address, from the built-in FIFA 21 code.</summary>
    public static string? ServerAddress()
    {
        try { return Fifa21OnlineManager.ParseInvite(VpsEdition.Code(true)).Hosts.FirstOrDefault(); }
        catch (FormatException) { return null; }
    }

    /// <summary>The newest release the server announces (throws when the server cannot be asked).</summary>
    public static async Task<Release> LatestAsync()
    {
        string host = ServerAddress() ?? throw new InvalidOperationException("This launcher was built without the server's address.");
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
        JsonObject latest = JsonNode.Parse(await http.GetStringAsync($"http://{host}/launcher/latest.json")) as JsonObject
            ?? throw new InvalidDataException("The server's update information is empty.");
        return Parse(latest, host);
    }

    public static Release Parse(JsonObject latest, string host)
    {
        if (!Version.TryParse(latest["version"]?.GetValue<string>(), out Version? version))
            throw new InvalidDataException("The server's update information has no valid version.");
        string download = latest["download"]?.GetValue<string>() is { Length: > 0 } url ? url : $"http://{host}/launcher/";
        // Only a web link is opened from it: the server's answer must not start a program or open a file.
        if (!Uri.TryCreate(download, UriKind.Absolute, out Uri? uri) || uri.Scheme is not ("http" or "https"))
            throw new InvalidDataException("The server's download link is not a web address.");
        return new Release(version, uri.AbsoluteUri, latest["notes"]?.GetValue<string>() ?? "");
    }

    /// <summary>True when <paramref name="latest"/> is newer than the running version.</summary>
    public static bool IsNewer(Release latest, Version? running) => running is null || latest.Version > running;
}
