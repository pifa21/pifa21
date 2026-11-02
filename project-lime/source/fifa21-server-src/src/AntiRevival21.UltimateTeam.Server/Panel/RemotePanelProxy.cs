using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Aurora21.UltimateTeam.Server.Panel;

/// <summary>
/// <c>remote-panel --host ADDRESS</c> (owner, 2026-10-18): the Admin Panel on the owner's PC for the accounts on another
/// host, without hosting. The page is served here on 127.0.0.1 and the owner signs in here (kevin); every panel request
/// is then signed with the owner's private key and run by that host's own server (<see cref="OwnerRemoteAdmin"/>), so each
/// change is saved in the database the player actually plays on.
/// </summary>
public sealed class RemotePanelProxy(HttpClient remote, ECDsa ownerKey, PanelAdmins admins)
{
    public static string DefaultKeyPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AntiRevival", "owner-admin", "owner-admin-key.pem");

    private (string Server, long Offset)? _hello;
    private readonly SemaphoreSlim _helloGate = new(1, 1);

    public static async Task<int> RunAsync(string host, string keyPath, int port, bool openBrowser = true)
    {
        if (!File.Exists(keyPath))
        {
            Console.Error.WriteLine($"The owner key was not found: {keyPath}\nRemote admin works only on the owner's PC.");
            return 2;
        }
        using var key = ECDsa.Create();
        key.ImportFromPem(File.ReadAllText(keyPath));
        var target = host.Contains(':') ? host : host + ":8090";
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = new Uri("http://" + target + "/"), Timeout = TimeSpan.FromSeconds(30) };
        var proxy = new RemotePanelProxy(http, key, new PanelAdmins(""));
        try
        {
            await proxy.HelloAsync(refresh: true, CancellationToken.None);
            Console.WriteLine($"Connected to the Anti Revival server at {target}.");
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or InvalidOperationException or JsonException)
        {
            Console.WriteLine($"The server at {target} does not answer yet ({error.Message}). It must be hosting with Anti Revival 3.0.3 (latest update); the panel keeps trying.");
        }
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            kestrel.Limits.MaxRequestBodySize = 8 * 1024 * 1024;
            kestrel.Listen(IPAddress.Loopback, port);
        });
        await using var app = builder.Build();
        app.Run(proxy.HandleAsync);
        await app.StartAsync();
        var url = $"http://127.0.0.1:{port}/panel/";
        Console.WriteLine($"Admin Panel for {target}: {url}  (sign in as kevin; close this window to stop)");
        if (openBrowser) try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch (Exception) { }
        await app.WaitForShutdownAsync();
        return 0;
    }

    public async Task HandleAsync(HttpContext context)
    {
        var path = context.Request.Path.Value ?? "/";
        var method = context.Request.Method;
        if (OperatorPanel.Refusal(context) is { } refused)
        {
            await OperatorPanel.Json(context, 403, new { error = refused });
            return;
        }
        if (method == "GET" && path is "/" or "/panel")
        {
            OperatorPanel.Redirect(context, "/panel/");
            return;
        }
        if (method == "GET" && path is "/panel/" or "/panel/index.html")
        {
            await OperatorPanel.StaticAsync(context, "index.html");
            return;
        }
        if (method == "GET" && Regex.Match(path, @"^/panel/([A-Za-z0-9_/-]+\.(js|css|woff2|png|svg))$") is { Success: true } asset && !path.StartsWith("/panel/assets/", StringComparison.Ordinal))
        {
            await OperatorPanel.StaticAsync(context, asset.Groups[1].Value);
            return;
        }
        if (!path.StartsWith("/panel/", StringComparison.Ordinal))
        {
            await OperatorPanel.Json(context, 404, new { error = "not found" });
            return;
        }
        var now = DateTimeOffset.UtcNow;
        var token = context.Request.Cookies.TryGetValue(PanelAdmins.CookieName, out var cookie) ? cookie : null;
        if (method == "POST" && path == "/panel/api/login")
        {
            JsonNode? body;
            try { body = await JsonNode.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted); }
            catch (JsonException) { body = null; }
            var name = body?["name"]?.GetValue<string>() ?? body?["username"]?.GetValue<string>();
            var result = admins.SignIn(name, body?["password"]?.GetValue<string>(), now);
            if (result.Session is null)
            {
                await OperatorPanel.Json(context, result.RetryAfterSeconds > 0 ? 429 : 401, new { error = result.Error, mode = "password", configured = true });
                return;
            }
            context.Response.Headers.SetCookie = $"{PanelAdmins.CookieName}={result.Token}; Path=/panel; HttpOnly; SameSite=Strict; Max-Age={12 * 3600}";
            await OperatorPanel.Json(context, 200, new { ok = true, mode = "password", name = result.Session.Name, role = PanelAdmins.RoleName(result.Session.Role) });
            return;
        }
        var session = admins.Find(token, now);
        if (method == "POST" && path == "/panel/api/logout")
        {
            admins.SignOut(token);
            context.Response.Headers.SetCookie = $"{PanelAdmins.CookieName}=; Path=/panel; HttpOnly; SameSite=Strict; Max-Age=0";
            await OperatorPanel.Json(context, 200, new { ok = true, mode = "password" });
            return;
        }
        if (path == "/panel/api/session")
        {
            if (session is null) await OperatorPanel.Json(context, 401, new { ok = false, mode = "password", configured = true });
            else await OperatorPanel.Json(context, 200, new { ok = true, mode = "password", name = session.Name, role = PanelAdmins.RoleName(session.Role) });
            return;
        }
        if (session is null)
        {
            await OperatorPanel.Json(context, 401, new { error = "Sign in first.", mode = "password" });
            return;
        }
        // shortcut: card pictures also come from the host (one signed request each); serve them from this PC's runtime if pages feel slow.
        using var buffer = new MemoryStream();
        await context.Request.Body.CopyToAsync(buffer, context.RequestAborted);
        HttpResponseMessage reply;
        try { reply = await ForwardAsync(method, path + context.Request.QueryString, buffer.ToArray(), context.Request.ContentType, context.RequestAborted); }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or InvalidOperationException or JsonException)
        {
            await OperatorPanel.Json(context, 502, new { error = $"The Anti Revival server at {remote.BaseAddress?.Authority} did not answer ({error.Message}). It must be hosting right now." });
            return;
        }
        using (reply)
        {
            context.Response.StatusCode = (int)reply.StatusCode;
            context.Response.ContentType = reply.Content.Headers.ContentType?.ToString();
            context.Response.Headers.CacheControl = "no-store";
            await reply.Content.CopyToAsync(context.Response.Body, context.RequestAborted);
        }
    }

    /// <summary>Sends one panel request, signed for the host's current server id; a restarted host is asked once for its new id.</summary>
    private async Task<HttpResponseMessage> ForwardAsync(string method, string path, byte[] body, string? contentType, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            var (server, offset) = await HelloAsync(refresh: false, cancellationToken);
            var time = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + offset;
            var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            var signature = ownerKey.SignData(OwnerRemoteAdmin.Canonical(server, time, nonce, method, path, body), HashAlgorithmName.SHA256);
            using var request = new HttpRequestMessage(HttpMethod.Post, OwnerRemoteAdmin.RequestPath.TrimStart('/')) { Content = new ByteArrayContent(body) };
            request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType is { Length: > 0 } ? contentType : "application/json");
            request.Headers.Add(OwnerRemoteAdmin.ServerHeader, server);
            request.Headers.Add(OwnerRemoteAdmin.TimeHeader, time.ToString(CultureInfo.InvariantCulture));
            request.Headers.Add(OwnerRemoteAdmin.NonceHeader, nonce);
            request.Headers.Add(OwnerRemoteAdmin.MethodHeader, method);
            request.Headers.Add(OwnerRemoteAdmin.PathHeader, path);
            request.Headers.Add(OwnerRemoteAdmin.SignatureHeader, Convert.ToBase64String(signature));
            var reply = await remote.SendAsync(request, cancellationToken);
            if ((int)reply.StatusCode != OwnerRemoteAdmin.MisdirectedStatus || attempt > 0) return reply;
            reply.Dispose();
            await HelloAsync(refresh: true, cancellationToken);
        }
    }

    private async Task<(string Server, long Offset)> HelloAsync(bool refresh, CancellationToken cancellationToken)
    {
        await _helloGate.WaitAsync(cancellationToken);
        try
        {
            if (!refresh && _hello is { } known) return known;
            using var reply = await remote.GetAsync(OwnerRemoteAdmin.HelloPath.TrimStart('/'), cancellationToken);
            var hello = JsonNode.Parse(await reply.Content.ReadAsStringAsync(cancellationToken)) as JsonObject;
            var server = hello?["server"]?.GetValue<string>() ?? throw new InvalidOperationException("that address is not an Anti Revival host with remote admin (update it to the latest 3.0.3)");
            if (hello["panel"]?.GetValue<bool>() != true) throw new InvalidOperationException("that host runs without its Admin Panel");
            var offset = (hello["time"]?.GetValue<long>() ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds()) - DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            _hello = (server, offset);
            return (server, offset);
        }
        finally { _helloGate.Release(); }
    }
}
