using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AntiRevival.Launcher;

/// <summary>
/// The Anti Grind hub on the VPS (services/hub, owner 2026-11-06): Discord sign-in, the dashboard, friends, direct matches,
/// tournaments and match notifications. The player's identity is their Discord account; the hub links it to one game account
/// (the clubs in both games). The session token is kept in this Windows user's local app data, never the Discord token.
/// </summary>
internal sealed class HubClient
{
    public const int CallbackPort = 47613;
    public static readonly string RedirectUri = $"http://127.0.0.1:{CallbackPort}/callback";
    private static readonly HttpClient Http = new(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(20) };

    public string BaseUrl { get; }
    public string? Token { get; private set; }
    public JsonObject? User { get; private set; }

    private static string SessionPath => Path.Combine(AppPaths.Root, "hub-session.json");

    public HubClient(string host)
    {
        BaseUrl = $"http://{host}";
        try
        {
            if (File.Exists(SessionPath) && JsonNode.Parse(File.ReadAllText(SessionPath)) is JsonObject saved && saved["base"]?.GetValue<string>() == BaseUrl)
            {
                Token = saved["token"]?.GetValue<string>();
                User = saved["user"] as JsonObject;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { }
    }

    public bool SignedIn => !string.IsNullOrEmpty(Token);
    public string Account => User?["account"]?.GetValue<string>() ?? "";

    private void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SessionPath)!);
        if (Token is null) { File.Delete(SessionPath); return; }
        string temporary = SessionPath + ".tmp";
        File.WriteAllText(temporary, new JsonObject { ["base"] = BaseUrl, ["token"] = Token, ["user"] = User?.DeepClone() }.ToJsonString());
        File.Move(temporary, SessionPath, overwrite: true);
    }

    public void Forget()
    {
        Token = null;
        User = null;
        try { Save(); } catch (IOException) { }
    }

    // ---- HTTP
    public Task<JsonObject> GetAsync(string path, CancellationToken cancel = default) => SendAsync(HttpMethod.Get, path, null, cancel);
    public Task<JsonObject> PostAsync(string path, JsonObject? body = null, CancellationToken cancel = default) => SendAsync(HttpMethod.Post, path, body ?? [], cancel);
    public Task<JsonObject> DeleteAsync(string path, CancellationToken cancel = default) => SendAsync(HttpMethod.Delete, path, null, cancel);

    private async Task<JsonObject> SendAsync(HttpMethod method, string path, JsonObject? body, CancellationToken cancel)
    {
        using var request = new HttpRequestMessage(method, BaseUrl + path);
        if (Token is not null) request.Headers.Authorization = new("Bearer", Token);
        if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        HttpResponseMessage response;
        try { response = await Http.SendAsync(request, cancel); }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException)
        {
            throw new HubException("The Anti Grind server did not answer. Check your internet connection.", 0);
        }
        using (response)
        {
            string text = await response.Content.ReadAsStringAsync(cancel);
            JsonObject? json = null;
            try { json = JsonNode.Parse(text) as JsonObject; } catch (JsonException) { }
            if (response.IsSuccessStatusCode && json is not null) return json;
            int status = (int)response.StatusCode;
            if (status == 401 && Token is not null) Forget();           // the session ended (signed out elsewhere, blocked, expired)
            throw new HubException(json?["error"]?.GetValue<string>() ?? $"The server answered {status}.", status);
        }
    }

    // ---- Discord sign-in (authorization code; the hub exchanges it with the client secret, which never leaves the VPS)
    public async Task<JsonObject> SignInWithDiscordAsync(string? previousAccount, Action<Uri> openBrowser, CancellationToken cancel)
    {
        JsonObject config = await GetAsync("/api/auth/config", cancel);
        if (config["configured"]?.GetValue<bool>() != true)
            throw new HubException("Discord sign-in is not set up on the server yet. Ask the owner.", 503);
        string state = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        string url = (config["authorizeUrl"]?.GetValue<string>() ?? "https://discord.com/oauth2/authorize")
                     + "?response_type=code&prompt=none"
                     + "&client_id=" + Uri.EscapeDataString(config["clientId"]!.GetValue<string>())
                     + "&scope=" + Uri.EscapeDataString(config["scope"]?.GetValue<string>() ?? "identify")
                     + "&redirect_uri=" + Uri.EscapeDataString(RedirectUri)
                     + "&state=" + state;
        var listener = new TcpListener(IPAddress.Loopback, CallbackPort);
        try { listener.Start(); }
        catch (SocketException) { throw new HubException($"Port {CallbackPort} on this PC is in use, so Discord cannot return to the launcher. Close other launchers and try again.", 0); }
        try
        {
            openBrowser(new Uri(url));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            timeout.CancelAfter(TimeSpan.FromMinutes(5));
            while (true)
            {
                using TcpClient client = await listener.AcceptTcpClientAsync(timeout.Token);
                using NetworkStream stream = client.GetStream();
                string? target = await ReadRequestTargetAsync(stream, timeout.Token);
                if (target is null || !target.StartsWith("/callback", StringComparison.Ordinal))
                {
                    await RespondAsync(stream, 404, "Not found.");
                    continue;
                }
                var query = ParseQuery(target);
                if (!query.TryGetValue("state", out string? got) || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(got), Encoding.ASCII.GetBytes(state)))
                {
                    await RespondAsync(stream, 400, "This sign-in link is not from this launcher. Go back to the launcher and press Sign in again.");
                    continue;
                }
                if (!query.TryGetValue("code", out string? code))
                {
                    await RespondAsync(stream, 200, "Sign-in cancelled. You can close this tab.");
                    throw new HubException(query.GetValueOrDefault("error") == "access_denied" ? "Discord sign-in was cancelled." : "Discord did not sign you in.", 0);
                }
                JsonObject reply;
                try
                {
                    reply = await PostAsync("/api/auth/discord", new JsonObject
                    {
                        ["code"] = code, ["redirectUri"] = RedirectUri, ["previousAccount"] = previousAccount, ["device"] = Environment.MachineName,
                    }, cancel);
                }
                catch (HubException error)
                {
                    await RespondAsync(stream, 200, "Sign-in failed: " + error.Message);
                    throw;
                }
                Token = reply["token"]!.GetValue<string>();
                User = reply["user"]?.DeepClone() as JsonObject;
                Save();
                await RespondAsync(stream, 200, $"Signed in as {User?["username"]?.GetValue<string>()}. You can close this tab and go back to Anti Grind.");
                return reply;
            }
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            throw new HubException("Discord sign-in timed out. Press Sign in again.", 0);
        }
        finally { listener.Stop(); }
    }

    public async Task SignOutAsync()
    {
        try { if (Token is not null) await PostAsync("/api/auth/signout"); }
        catch (HubException) { }
        Forget();
    }

    /// <summary>Refreshes the signed-in user (and the dashboard) from the hub.</summary>
    public async Task<JsonObject> DashboardAsync(CancellationToken cancel = default)
    {
        JsonObject me = await GetAsync("/api/me", cancel);
        if (me["user"] is JsonObject user)
        {
            User = (JsonObject)user.DeepClone();
            try { Save(); } catch (IOException) { }
        }
        return me;
    }

    private static async Task<string?> ReadRequestTargetAsync(NetworkStream stream, CancellationToken cancel)
    {
        var buffer = new byte[8192];
        int total = 0;
        while (total < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(total), cancel);
            if (read == 0) break;
            total += read;
            if (Encoding.ASCII.GetString(buffer, 0, total).Contains("\r\n\r\n", StringComparison.Ordinal)) break;
        }
        string head = Encoding.ASCII.GetString(buffer, 0, total);
        string[] parts = head.Split("\r\n", 2)[0].Split(' ');
        return parts.Length >= 2 && parts[0] == "GET" ? parts[1] : null;
    }

    private static async Task RespondAsync(NetworkStream stream, int status, string message)
    {
        string html = "<!doctype html><meta charset=utf-8><title>Anti Grind</title><body style=\"background:#0d0d12;color:#eee;font:16px Segoe UI,sans-serif;"
                      + "display:flex;align-items:center;justify-content:center;height:90vh\"><div style=\"text-align:center\"><h2 style=\"color:#b07cff\">ANTI GRIND</h2><p>"
                      + WebUtility.HtmlEncode(message) + "</p></div>";
        byte[] body = Encoding.UTF8.GetBytes(html);
        byte[] head = Encoding.ASCII.GetBytes($"HTTP/1.1 {status} OK\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(head);
        await stream.WriteAsync(body);
    }

    public static Dictionary<string, string> ParseQuery(string target)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        int q = target.IndexOf('?');
        if (q < 0) return result;
        foreach (string pair in target[(q + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] kv = pair.Split('=', 2);
            result[Uri.UnescapeDataString(kv[0])] = kv.Length > 1 ? Uri.UnescapeDataString(kv[1].Replace('+', ' ')) : "";
        }
        return result;
    }
}

internal sealed class HubException(string message, int status) : Exception(message)
{
    public int Status { get; } = status;
}

/// <summary>Hub notification text: <c>{time:EPOCH}</c> becomes the moment in this PC's time zone.</summary>
internal static partial class HubText
{
    public static string LocalTimes(string text, TimeZoneInfo? zone = null, CultureInfo? culture = null) =>
        TimePlaceholder().Replace(text, match =>
        {
            DateTimeOffset at = DateTimeOffset.FromUnixTimeSeconds(long.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture));
            DateTime local = TimeZoneInfo.ConvertTime(at, zone ?? TimeZoneInfo.Local).DateTime;
            return local.ToString("ddd d MMM, HH:mm", culture ?? CultureInfo.CurrentCulture);
        });

    public static string When(long epoch, TimeZoneInfo? zone = null) => epoch <= 0 ? "Not scheduled"
        : TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeSeconds(epoch), zone ?? TimeZoneInfo.Local).DateTime.ToString("ddd d MMM, HH:mm", CultureInfo.CurrentCulture);

    /// <summary>"in 2 h 5 min", "12 min ago" relative to the server's clock (never this PC's, which may be wrong).</summary>
    public static string Relative(long epoch, long serverNow)
    {
        long seconds = epoch - serverNow;
        long abs = Math.Abs(seconds);
        string span = abs < 60 ? "less than a minute" : abs < 3600 ? $"{abs / 60} min" : abs < 86400 ? $"{abs / 3600} h {abs % 3600 / 60} min" : $"{abs / 86400} d {abs % 86400 / 3600} h";
        return seconds >= 0 ? "in " + span : span + " ago";
    }

    public static string FormatName(string format) => format switch
    {
        "knockout1" => "Knockout (one match)",
        "knockout2" => "Knockout (two legs)",
        "groups_knockout" => "Groups, then knockout",
        "league" => "League",
        _ => format,
    };

    public static string KindName(string kind) => kind == "online_friendlies" ? "Online Friendlies" : "Friendly Competition";

    [GeneratedRegex(@"\{time:(\d{1,12})\}")]
    private static partial Regex TimePlaceholder();
}

/// <summary>Which hub notifications this PC has already shown (a notification is never shown twice, across restarts).</summary>
internal sealed class NotificationLedger(string path)
{
    private long lastShown = -1;

    public long LastShown
    {
        get
        {
            if (lastShown >= 0) return lastShown;
            try { lastShown = File.Exists(path) && long.TryParse(File.ReadAllText(path).Trim(), out long value) ? value : 0; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { lastShown = 0; }
            return lastShown;
        }
    }

    /// <summary>The notifications newer than the last shown, oldest first; remembers the newest. On the very first poll
    /// nothing is shown as a toast (old news), only remembered.</summary>
    public List<JsonObject> TakeNew(JsonArray notifications)
    {
        long before = LastShown;
        var fresh = notifications.OfType<JsonObject>().Where(n => (n["id"]?.GetValue<long>() ?? 0) > before)
            .OrderBy(n => n["id"]!.GetValue<long>()).ToList();
        if (fresh.Count == 0) return [];
        lastShown = fresh[^1]["id"]!.GetValue<long>();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, lastShown.ToString(CultureInfo.InvariantCulture));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return before == 0 ? [] : fresh;
    }
}

/// <summary>
/// Discord Rich Presence over Discord's local IPC pipe (the desktop app): "Anti Grind · FIFA 21 · In a match". Best effort:
/// nothing happens when Discord is not running.
/// </summary>
internal sealed class DiscordPresence(string clientId) : IDisposable
{
    private NamedPipeClientStream? pipe;
    private readonly long started = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    public async Task SetAsync(string details, string state, string? inviteUrl)
    {
        try
        {
            if (pipe is not { IsConnected: true })
            {
                pipe?.Dispose();
                pipe = null;
                for (int i = 0; i < 10 && pipe is null; i++)
                {
                    var candidate = new NamedPipeClientStream(".", $"discord-ipc-{i}", PipeDirection.InOut, PipeOptions.Asynchronous);
                    try { await candidate.ConnectAsync(150); pipe = candidate; }
                    catch (Exception error) when (error is TimeoutException or IOException) { candidate.Dispose(); }
                }
                if (pipe is null) return;
                await WriteAsync(0, new JsonObject { ["v"] = 1, ["client_id"] = clientId });
                await ReadAsync();
            }
            var activity = new JsonObject
            {
                ["details"] = details, ["state"] = state,
                ["timestamps"] = new JsonObject { ["start"] = started },
                ["assets"] = new JsonObject { ["large_image"] = "logo", ["large_text"] = "Anti Grind" },
            };
            if (inviteUrl is { Length: > 0 }) activity["buttons"] = new JsonArray(new JsonObject { ["label"] = "Join Anti Grind", ["url"] = inviteUrl });
            await WriteAsync(1, new JsonObject
            {
                ["cmd"] = "SET_ACTIVITY", ["nonce"] = Guid.NewGuid().ToString(),
                ["args"] = new JsonObject { ["pid"] = Environment.ProcessId, ["activity"] = activity },
            });
            await ReadAsync();
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException or InvalidOperationException)
        {
            pipe?.Dispose();
            pipe = null;
        }
    }

    private async Task WriteAsync(int op, JsonObject payload)
    {
        byte[] body = Encoding.UTF8.GetBytes(payload.ToJsonString());
        var frame = new byte[8 + body.Length];
        BitConverter.TryWriteBytes(frame.AsSpan(0, 4), op);
        BitConverter.TryWriteBytes(frame.AsSpan(4, 4), body.Length);
        body.CopyTo(frame, 8);
        await pipe!.WriteAsync(frame);
        await pipe.FlushAsync();
    }

    private async Task ReadAsync()
    {
        var head = new byte[8];
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await pipe!.ReadExactlyAsync(head, timeout.Token);
        int length = BitConverter.ToInt32(head, 4);
        if (length is < 0 or > 1 << 20) throw new IOException("bad Discord IPC frame");
        await pipe.ReadExactlyAsync(new byte[length], timeout.Token);
    }

    public void Dispose() => pipe?.Dispose();
}
