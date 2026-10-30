using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Pifa21.SelfHost.Launcher;

/// <summary>A finished Discord sign-in: the signer's session key (used like a player key) and the account it names.</summary>
public sealed record SignedIn(string SessionKey, string DiscordId, string? Name, DateTimeOffset? Expires);

/// <summary>
/// The launcher's half of the signer's Discord sign-in (signer DiscordLogin): listen once on a random 127.0.0.1 port,
/// open the browser at the signer's /v1/discord/start with that port, a fresh state and a PKCE S256 challenge, take the
/// one-time code the browser brings back, and redeem it with the verifier. Only a request carrying this sign-in's state
/// is accepted; nothing else on the PC can finish it without the verifier.
/// </summary>
public static class DiscordSignIn
{
    public static async Task<SignedIn> RunAsync(ServerApi api, Action<Uri> openBrowser, Action<string> info, TimeSpan timeout, CancellationToken cancel)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var state = Base64Url(RandomNumberGenerator.GetBytes(24));
            var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
            var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
            var start = new Uri(api.Signer, $"v1/discord/start?port={port}&state={state}&challenge={challenge}");
            info($"Opening Discord sign-in in your browser. If nothing opens, visit: {start}");
            openBrowser(start);

            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            limit.CancelAfter(timeout);
            string code;
            try { code = await WaitForCodeAsync(listener, state, limit.Token); }
            catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
            {
                throw new LaunchRefusedException($"Discord sign-in was not finished within {timeout.TotalMinutes:0} minutes.");
            }
            return await api.RedeemDiscordAsync(code, verifier, cancel);
        }
        finally
        {
            listener.Stop();
        }
    }

    /// <summary>Opens a URL in the player's browser, never elevated on Windows (explorer.exe hands it to the user's shell).</summary>
    public static void OpenBrowser(Uri url)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var start = Native.IsWine() ? new ProcessStartInfo("winebrowser", url.ToString()) : new ProcessStartInfo("explorer.exe", $"\"{url}\"");
                start.UseShellExecute = false;
                Process.Start(start)?.Dispose();
            }
            else
            {
                Process.Start(new ProcessStartInfo(OperatingSystem.IsMacOS() ? "open" : "xdg-open", url.ToString()) { UseShellExecute = false })?.Dispose();
            }
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // The URL is already printed for the player to open by hand.
        }
    }

    private static async Task<string> WaitForCodeAsync(TcpListener listener, string state, CancellationToken cancel)
    {
        while (true)
        {
            using var client = await listener.AcceptTcpClientAsync(cancel);
            await using var stream = client.GetStream();
            var target = await ReadRequestTargetAsync(stream, cancel);
            var query = target is not null && target.StartsWith("/callback?", StringComparison.Ordinal) ? ParseQuery(target["/callback?".Length..]) : null;
            if (query is null || !query.TryGetValue("state", out var returned) || returned != state)
            {
                // A browser's favicon request or anything not carrying this sign-in's state: ignored.
                await RespondAsync(stream, 404, "Not found.", cancel);
                continue;
            }
            if (query.TryGetValue("code", out var code) && code.Length is > 0 and <= 256)
            {
                await RespondAsync(stream, 200, "Signed in. You can close this tab and go back to the PIFA 21 launcher.", cancel);
                return code;
            }
            var reason = query.GetValueOrDefault("error") switch
            {
                "not_allowed" => "This Discord account is not on this server's player list. Ask the server operator to add it.",
                "denied" => "Discord sign-in was cancelled.",
                "discord_unavailable" => "The server could not reach Discord. Try again in a minute.",
                _ => "Discord sign-in failed.",
            };
            await RespondAsync(stream, 200, reason, cancel);
            throw new LaunchRefusedException(reason);
        }
    }

    private static async Task<string?> ReadRequestTargetAsync(NetworkStream stream, CancellationToken cancel)
    {
        var buffer = new byte[8192];
        var length = 0;
        while (length < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(length), cancel);
            if (read == 0) break;
            length += read;
            if (Encoding.ASCII.GetString(buffer, 0, length).Contains("\r\n\r\n", StringComparison.Ordinal)) break;
        }
        var line = Encoding.ASCII.GetString(buffer, 0, length).Split("\r\n", 2)[0].Split(' ');
        return line.Length == 3 && line[0] == "GET" ? line[1] : null;
    }

    private static Dictionary<string, string> ParseQuery(string query) =>
        query.Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(pair => pair.Split('=', 2))
            .Where(pair => pair.Length == 2)
            .GroupBy(pair => Uri.UnescapeDataString(pair[0]))
            .ToDictionary(group => group.Key, group => Uri.UnescapeDataString(group.First()[1]));

    private static async Task RespondAsync(NetworkStream stream, int status, string message, CancellationToken cancel)
    {
        var body = Encoding.UTF8.GetBytes($"<!doctype html><meta charset=utf-8><title>PIFA 21</title><p style=\"font:16px sans-serif\">{WebUtility.HtmlEncode(message)}</p>");
        var head = Encoding.ASCII.GetBytes($"HTTP/1.1 {status} {(status == 200 ? "OK" : "Not Found")}\r\nContent-Type: text/html; charset=utf-8\r\n" +
                                          $"Content-Length: {body.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(head, cancel);
        await stream.WriteAsync(body, cancel);
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
