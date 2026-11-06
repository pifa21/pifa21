using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace AntiRevival.Launcher.Tests;

/// <summary>The launcher's Anti Grind hub pieces that need no window: times, notification de-duplication, Discord sign-in.</summary>
public sealed class HubTests
{
    [Fact]
    public void ServerTimesAreShownInThePlayersTimeZone()
    {
        // 2027-01-15 18:00 UTC is 20:00 in Cairo (UTC+2) and 13:00 in New York (UTC-5).
        long epoch = new DateTimeOffset(2027, 1, 15, 18, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        var cairo = TimeZoneInfo.CreateCustomTimeZone("t+2", TimeSpan.FromHours(2), "t+2", "t+2");
        var newYork = TimeZoneInfo.CreateCustomTimeZone("t-5", TimeSpan.FromHours(-5), "t-5", "t-5");
        string text = $"Semi-final at {{time:{epoch}}}.";
        Assert.Equal("Semi-final at Fri 15 Jan, 20:00.", HubText.LocalTimes(text, cairo, CultureInfo.InvariantCulture));
        Assert.Equal("Semi-final at Fri 15 Jan, 13:00.", HubText.LocalTimes(text, newYork, CultureInfo.InvariantCulture));
        Assert.Equal("No placeholder", HubText.LocalTimes("No placeholder"));
    }

    [Fact]
    public void RelativeTimesUseTheServersClock()
    {
        Assert.Equal("in 15 min", HubText.Relative(1_000 + 900, 1_000));
        Assert.Equal("5 min ago", HubText.Relative(1_000, 1_300));
        Assert.Equal("in 1 d 2 h", HubText.Relative(1_000 + 93_600, 1_000));
    }

    [Fact]
    public void NotificationsAreShownOnceAcrossRestartsAndNotOnTheFirstPoll()
    {
        string path = Path.Combine(Path.GetTempPath(), "ag-ledger-" + Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            JsonArray Page(params long[] ids) => new(ids.Select(id => (JsonNode?)new JsonObject { ["id"] = id, ["title"] = $"n{id}" }).ToArray());
            var ledger = new NotificationLedger(path);
            Assert.Empty(ledger.TakeNew(Page(3, 2, 1)));                 // first poll: old news, only remembered
            Assert.Empty(ledger.TakeNew(Page(3, 2, 1)));
            Assert.Equal(new long[] { 4, 5 }, ledger.TakeNew(Page(5, 4, 3)).Select(n => n["id"]!.GetValue<long>()));
            var restarted = new NotificationLedger(path);               // the launcher restarts
            Assert.Empty(restarted.TakeNew(Page(5, 4)));
            Assert.Equal(new long[] { 6 }, restarted.TakeNew(Page(6, 5)).Select(n => n["id"]!.GetValue<long>()));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void CallbackQueryIsParsed()
    {
        var q = HubClient.ParseQuery("/callback?code=abc%2Bd&state=12ef&extra");
        Assert.Equal("abc+d", q["code"]);
        Assert.Equal("12ef", q["state"]);
        Assert.Equal("", q["extra"]);
        Assert.Empty(HubClient.ParseQuery("/callback"));
    }

    [Fact]
    public async Task DiscordSignInChecksStateAndSendsTheCodeToTheHub()
    {
        // A fake hub (auth config + code exchange) and a fake browser that follows the authorize URL's redirect.
        var hubListener = new TcpListener(IPAddress.Loopback, 0);
        hubListener.Start();
        int hubPort = ((IPEndPoint)hubListener.LocalEndpoint).Port;
        string? postedBody = null;
        var hubTask = Task.Run(async () =>
        {
            for (int i = 0; i < 2; i++)
            {
                using TcpClient c = await hubListener.AcceptTcpClientAsync();
                using NetworkStream s = c.GetStream();
                var buffer = new byte[16384];
                int n = 0;
                string text = "";
                do
                {
                    n += await s.ReadAsync(buffer.AsMemory(n));
                    text = Encoding.UTF8.GetString(buffer, 0, n);
                } while (!text.Contains("\r\n\r\n") || (text.Contains("Content-Length: ") && text.Length < text.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4
                         + int.Parse(text.Split("Content-Length: ")[1].Split("\r\n")[0], CultureInfo.InvariantCulture)));
                string reply = text.StartsWith("GET /api/auth/config", StringComparison.Ordinal)
                    ? "{\"configured\":true,\"clientId\":\"1554984399089701005\",\"scope\":\"identify\",\"authorizeUrl\":\"https://discord.example/authorize\"}"
                    : "{\"token\":\"session-1\",\"user\":{\"discordId\":\"201\",\"username\":\"alpha\",\"account\":\"kevin\"}}";
                if (!text.StartsWith("GET", StringComparison.Ordinal)) postedBody = text[(text.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4)..];
                byte[] body = Encoding.UTF8.GetBytes(reply);
                await s.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n"));
                await s.WriteAsync(body);
            }
        });
        string root = Path.Combine(Path.GetTempPath(), "ag-hub-" + Guid.NewGuid().ToString("N"));
        Environment.SetEnvironmentVariable("ANTIREVIVAL_ROOT", root);
        try
        {
            var client = new HubClient($"127.0.0.1:{hubPort}");
            using var http = new HttpClient();
            JsonObject reply = await client.SignInWithDiscordAsync(authorize =>
            {
                var q = HubClient.ParseQuery(authorize.PathAndQuery);
                Assert.Equal(HubClient.RedirectUri, q["redirect_uri"]);
                // A forged callback (wrong state) is refused; the real one signs in.
                _ = Task.Run(async () =>
                {
                    using HttpResponseMessage refused = await http.GetAsync($"{HubClient.RedirectUri}?code=evil&state=0000");
                    Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
                    string bad = await refused.Content.ReadAsStringAsync();
                    Assert.Contains("not from this launcher", bad);
                    await http.GetStringAsync($"{HubClient.RedirectUri}?code=good-code&state={q["state"]}");
                });
            }, CancellationToken.None);
            await hubTask;
            Assert.Equal("session-1", client.Token);
            Assert.Equal("kevin", client.Account);
            Assert.Contains("\"code\":\"good-code\"", postedBody);
            Assert.DoesNotContain("previousAccount", postedBody);            // no account is chosen on this PC
            Assert.True(new HubClient($"127.0.0.1:{hubPort}").SignedIn);             // the session is kept for the next start
        }
        finally
        {
            hubListener.Stop();
            Environment.SetEnvironmentVariable("ANTIREVIVAL_ROOT", null);
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }
}
