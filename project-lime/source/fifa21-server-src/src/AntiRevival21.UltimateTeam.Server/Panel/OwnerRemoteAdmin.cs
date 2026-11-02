using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Aurora21.UltimateTeam.Server.Panel;

/// <summary>
/// The owner's remote Admin Panel (owner, 2026-10-18): accounts live on whichever PC hosts them, so the owner manages them
/// on that host's own server, from his own PC, without hosting. A host answers <c>/antirevival/v1/admin</c> on its FUT
/// port (8090, the port its guests already reach):
/// <list type="bullet">
/// <item><c>GET /antirevival/v1/admin/hello</c>: this server's random id (new at every start) and its clock;</item>
/// <item><c>POST /antirevival/v1/admin</c>: one Admin Panel request (any <c>/panel/</c> route but sign-in), signed with the
/// owner's private key, which exists only on the owner's PC. This server holds only the public key, so no file it ships
/// can sign. The signature covers this server's id, the time, a one-time nonce, the method, the path and the body's hash,
/// so a request cannot be changed, replayed or sent to another server. No password crosses the network.</item>
/// </list>
/// The request then runs through this host's own <see cref="OperatorPanel"/> as <c>kevin (remote)</c>: the same checks,
/// the same database transactions, and the same audit log (with the real sender address) as a change made on this PC.
/// </summary>
public sealed class OwnerRemoteAdmin(ECDsa ownerKey)
{
    public const string HelloPath = "/antirevival/v1/admin/hello";
    public const string RequestPath = "/antirevival/v1/admin";
    public const string ServerHeader = "X-AR-Admin-Server", TimeHeader = "X-AR-Admin-Time", NonceHeader = "X-AR-Admin-Nonce",
        MethodHeader = "X-AR-Admin-Method", PathHeader = "X-AR-Admin-Path", SignatureHeader = "X-AR-Admin-Signature";
    public const string RemoteName = PanelAdmins.OwnerName + " (remote)";
    public const int MisdirectedStatus = 421;

    /// <summary>A signed request older or newer than this (by this server's clock) is refused.</summary>
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(2);
    private const int MaxBodyBytes = 8 * 1024 * 1024;

    /// <summary>The owner's public key (P-256, SubjectPublicKeyInfo). Its private half is only on the owner's PC.</summary>
    public const string OwnerPublicKey =
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE+wZsVho9QBTlTW3lxh1xf3YzOTu/Y7KdTELv6j3IdEh3cXRgxgd1Wiewwylsi+n4sIx6XBi5BfsJQF7R65POcQ==";

    public static OwnerRemoteAdmin Default { get; } = new(PublicKey(OwnerPublicKey));

    public static ECDsa PublicKey(string spki)
    {
        var key = ECDsa.Create();
        key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(spki), out _);
        return key;
    }

    /// <summary>This server's id: a signed request names it, so it is valid here only and only until a restart.</summary>
    public string ServerId { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    private readonly ConcurrentDictionary<string, DateTimeOffset> _nonces = new(StringComparer.Ordinal);

    /// <summary>The exact bytes signed: every field of the request, the body as its SHA-256.</summary>
    public static byte[] Canonical(string server, long time, string nonce, string method, string path, ReadOnlySpan<byte> body) =>
        Encoding.UTF8.GetBytes(string.Join('\n', "anti-revival-admin-v1", server, time.ToString(CultureInfo.InvariantCulture), nonce,
            method, path, Convert.ToHexString(SHA256.HashData(body))));

    public static bool Owns(PathString path) => path.StartsWithSegments(RequestPath);

    public async Task HandleAsync(HttpContext context, OperatorPanel? panel, ILogger log, Func<DateTimeOffset>? clock = null)
    {
        var now = (clock ?? (() => DateTimeOffset.UtcNow))();
        var request = context.Request;
        var remote = context.Connection.RemoteIpAddress;
        async Task Reply(int status, string error) => await Write(context, status, new JsonObject { ["error"] = error }.ToJsonString());
        if (request.Path == HelloPath && HttpMethods.IsGet(request.Method))
        {
            await Write(context, 200, new JsonObject { ["server"] = ServerId, ["time"] = now.ToUnixTimeSeconds(), ["panel"] = panel is not null }.ToJsonString());
            return;
        }
        if (request.Path != RequestPath || !HttpMethods.IsPost(request.Method))
        {
            await Reply(404, "not found");
            return;
        }
        string Header(string name) => request.Headers[name].ToString();
        var (server, timeText, nonce, method, path) = (Header(ServerHeader), Header(TimeHeader), Header(NonceHeader), Header(MethodHeader), Header(PathHeader));
        byte[] signature;
        try { signature = Convert.FromBase64String(Header(SignatureHeader)); }
        catch (FormatException) { signature = []; }
        if (request.ContentLength > MaxBodyBytes)
        {
            await Reply(413, "Request body too large.");
            return;
        }
        using var buffer = new MemoryStream();
        await request.Body.CopyToAsync(buffer, context.RequestAborted);
        var body = buffer.ToArray();
        if (body.Length > MaxBodyBytes)
        {
            await Reply(413, "Request body too large.");
            return;
        }
        if (!long.TryParse(timeText, NumberStyles.None, CultureInfo.InvariantCulture, out var time) || nonce.Length is < 16 or > 64 ||
            method is not ("GET" or "POST" or "PUT" or "PATCH" or "DELETE") || !path.StartsWith("/panel/", StringComparison.Ordinal) ||
            signature.Length == 0 ||
            !ownerKey.VerifyData(Canonical(server, time, nonce, method, path, body), signature, HashAlgorithmName.SHA256))
        {
            log.LogWarning("OWNER ADMIN refused an unsigned or wrongly signed request from {Remote}", remote);
            await Reply(401, "Not signed by the owner.");
            return;
        }
        // Signed by the owner, but for another server (or before this one restarted): the panel asks for the id again.
        // 421 (Misdirected Request) is never a panel answer, so the owner's PC can retry it without repeating a change.
        if (server != ServerId)
        {
            await Reply(MisdirectedStatus, "server_changed");
            return;
        }
        if ((now - DateTimeOffset.FromUnixTimeSeconds(time)).Duration() > Window)
        {
            await Reply(401, "The request is too old (check the PC clock).");
            return;
        }
        foreach (var (old, expiry) in _nonces) if (expiry < now) _nonces.TryRemove(old, out _);
        if (!_nonces.TryAdd(nonce, now + Window + Window))
        {
            log.LogWarning("OWNER ADMIN refused a replayed request from {Remote}", remote);
            await Reply(401, "This request was already used.");
            return;
        }
        var api = path.Split('?', 2)[0].TrimEnd('/');
        if (api is "/panel/api/login" or "/panel/api/logout")
        {
            await Reply(400, "Sign-in happens on the owner's PC.");
            return;
        }
        if (panel is null)
        {
            await Reply(503, "This host runs without its Admin Panel.");
            return;
        }

        // The signed request, run by this host's own panel exactly like a request on this PC.
        var inner = new DefaultHttpContext();
        var query = path.IndexOf('?');
        inner.Request.Method = method;
        inner.Request.Path = query < 0 ? path : path[..query];
        if (query >= 0) inner.Request.QueryString = new QueryString(path[query..]);
        inner.Request.Host = new HostString("127.0.0.1");
        inner.Request.ContentType = request.ContentType;
        inner.Request.ContentLength = body.Length;
        inner.Request.Body = new MemoryStream(body);
        inner.Connection.RemoteIpAddress = remote;
        inner.Connection.LocalIpAddress = IPAddress.Loopback;
        inner.RequestAborted = context.RequestAborted;
        inner.Response.Body = new MemoryStream();
        inner.Items[OperatorPanel.OwnerRemoteItem] = new PanelSession(RemoteName, PanelRole.Admin, now + Window, "owner-remote");
        if (method != "GET") log.LogInformation("OWNER ADMIN {Method} {Path} from {Remote}", method, path, remote);
        await panel.HandleAsync(inner);
        context.Response.StatusCode = inner.Response.StatusCode;
        context.Response.ContentType = inner.Response.ContentType;
        context.Response.Headers.CacheControl = "no-store";
        inner.Response.Body.Position = 0;
        await inner.Response.Body.CopyToAsync(context.Response.Body, context.RequestAborted);
    }

    private static async Task Write(HttpContext context, int status, string json)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.ContentLength = bytes.Length;
        context.Response.Headers.CacheControl = "no-store";
        await context.Response.Body.WriteAsync(bytes, context.RequestAborted);
    }
}
