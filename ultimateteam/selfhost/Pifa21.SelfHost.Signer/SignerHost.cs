using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;

namespace Pifa21.SelfHost.Signer;

/// <summary>What <c>serve</c> runs with; <paramref name="Discord"/> null turns Discord sign-in off and
/// <paramref name="AdminListen"/> null the admin page (a loopback http URL with a port otherwise).</summary>
public sealed record SignerOptions(string Issuer, string Listen, int LifetimeSeconds, DiscordSettings? Discord, string? AdminListen = null);

/// <summary>The signer's HTTP routes, all under /signer/v1 on one loopback listener that the HTTPS proxy publishes.</summary>
public static class SignerHost
{
    public static WebApplication Build(SignerOptions options, ECDsa key, PlayerKeyStore players, SessionStore sessions,
        HttpMessageHandler? discordHandler = null)
    {
        var signer = new LaunchProofSigner(key, options.Issuer, options.LifetimeSeconds);
        var login = options.Discord is { } discord ? new DiscordLogin(discord, players, sessions, discordHandler) : null;
        var proofs = new LaunchProofEndpoint(players, signer, sessions, options.Discord?.AnyAccount ?? false);

        int? adminPort = null;
        if (options.AdminListen is { } adminUrl)
        {
            if (!Uri.TryCreate(adminUrl, UriKind.Absolute, out var admin) || admin.Scheme != Uri.UriSchemeHttp || !admin.IsLoopback || admin.IsDefaultPort)
                throw new ArgumentException("SIGNER_ADMIN_LISTEN must be a loopback http URL with a port, e.g. http://127.0.0.1:18450 (or off).");
            adminPort = admin.Port;
        }

        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls(adminPort is null ? [options.Listen] : [options.Listen, options.AdminListen!]);
        builder.Services.AddRateLimiter(limits =>
        {
            limits.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            // Per presented key (hashed, so the limiter never holds a key): a launcher asks once per Play.
            limits.AddPolicy("proof", context => RateLimitPartition.GetFixedWindowLimiter(
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(context.Request.Headers.Authorization.ToString())))[..16],
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
            // Behind the proxy every caller is loopback, so the sign-in routes share one budget.
            limits.AddFixedWindowLimiter("login", window =>
            {
                window.PermitLimit = 120;
                window.Window = TimeSpan.FromMinutes(1);
                window.QueueLimit = 0;
            });
        });
        var app = builder.Build();
        app.Lifetime.ApplicationStopped.Register(signer.Dispose);
        app.UseRateLimiter();
        app.Use(async (context, next) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            await next();
        });

        app.MapGet("/signer/v1/health", () => Results.Json(new { ok = true, issuer = options.Issuer, algorithm = "ES256", discord = login is not null }));
        app.MapPost("/signer/v1/launch-proof", (HttpContext context) =>
        {
            var (status, body, discordId) = proofs.Handle(context.Request.Headers.Authorization.ToString());
            if (status == 503) app.Logger.LogError("players.json or sessions.json could not be read; launch proofs are refused until it is fixed");
            if (discordId is not null) app.Logger.LogInformation("LAUNCH PROOF issued for {DiscordId}", discordId);
            return Results.Json(body, statusCode: status);
        }).RequireRateLimiting("proof");

        if (login is not null)
        {
            app.MapGet("/signer/v1/discord/start", (HttpContext context) =>
                Step(login.Start(context.Request.Query["port"], context.Request.Query["state"], context.Request.Query["challenge"]))).RequireRateLimiting("login");
            // Explicit Task<IResult>: an async (HttpContext) lambda otherwise binds as a RequestDelegate and its result is dropped.
            app.MapGet("/signer/v1/discord/callback", async Task<IResult> (HttpContext context) =>
                Step(await login.CallbackAsync(context.Request.Query["code"], context.Request.Query["state"], context.Request.Query["error"],
                    context.RequestAborted))).RequireRateLimiting("login");
            app.MapPost("/signer/v1/discord/redeem", async Task<IResult> (HttpContext context) =>
            {
                string? code = null, verifier = null;
                try
                {
                    using var body = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
                    code = body.RootElement.TryGetProperty("code", out var c) ? c.GetString() : null;
                    verifier = body.RootElement.TryGetProperty("verifier", out var v) ? v.GetString() : null;
                }
                catch (JsonException) { }
                var session = login.Redeem(code, verifier);
                if (session is not { } created) return Results.Json(new { ok = false, error = "invalid_login" }, statusCode: 401);
                app.Logger.LogInformation("DISCORD SIGN-IN session for {DiscordId}", created.Entry.DiscordId);
                return Results.Json(new
                {
                    ok = true, sessionKey = created.Key, discordId = created.Entry.DiscordId, name = created.Entry.Name, expires = created.Entry.Expires,
                });
            }).RequireRateLimiting("login");
        }
        if (adminPort is { } port) MapAdmin(app, new AdminApi(players, sessions, options), port);
        return app;
    }

    /// <summary>The admin page and its API, answered only on the admin listener (AdminApi.Refusal).</summary>
    private static void MapAdmin(WebApplication app, AdminApi admin, int port)
    {
        var group = app.MapGroup("/admin").AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            AdminApi.Harden(http.Response);
            if (AdminApi.Refusal(http, port) is { } refusal) return Results.Json(AdminApi.Error(refusal.Error), statusCode: refusal.Status);
            return await next(context);
        });
        // Routing matches /admin and /admin/ alike; the page's relative URLs need the slash.
        group.MapGet("/", (HttpContext context) => context.Request.Path.Value?.EndsWith('/') == true
            ? Page("index.html", "text/html; charset=utf-8")
            : Results.Redirect("/admin/"));
        group.MapGet("/admin.js", () => Page("admin.js", "text/javascript; charset=utf-8"));
        group.MapGet("/admin.css", () => Page("admin.css", "text/css; charset=utf-8"));
        group.MapGet("/api/state", () => Guarded(() => (200, admin.State())));
        group.MapPost("/api/players", async Task<IResult> (HttpContext context) =>
        {
            var body = await ReadJsonAsync(context);
            return Guarded(() => admin.Add(body), app, "ADMIN added player");
        });
        group.MapPost("/api/players/{id}/name", async Task<IResult> (string id, HttpContext context) =>
        {
            var body = await ReadJsonAsync(context);
            return Guarded(() => admin.Rename(id, body), app, "ADMIN renamed player", id);
        });
        group.MapPost("/api/players/{id}/key", (string id) => Guarded(() => admin.NewKey(id), app, "ADMIN issued a new key for", id));
        group.MapPost("/api/players/{id}/sign-out", (string id) => Guarded(() => admin.SignOut(id), app, "ADMIN signed out", id));
        group.MapDelete("/api/players/{id}", (string id) => Guarded(() => admin.Remove(id), app, "ADMIN removed player", id));
    }

    private static IResult Guarded(Func<(int, object)> change, WebApplication? app = null, string? what = null, string? id = null)
    {
        var (status, body) = AdminApi.Guard(change);
        // Ids only: never a key, a name the operator typed, or a session.
        if (app is not null && what is not null && status == 200) app.Logger.LogInformation("{What} {Id}", what, id ?? "(new)");
        return Results.Json(body, statusCode: status);
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpContext context)
    {
        try
        {
            using var document = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return default;
        }
    }

    private static IResult Page(string name, string type)
    {
        using var stream = typeof(SignerHost).Assembly.GetManifestResourceStream("admin/" + name)
                           ?? throw new InvalidOperationException($"The admin page file {name} is missing from the build.");
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return Results.Bytes(memory.ToArray(), type);
    }

    private static IResult Step(LoginStep step) =>
        step.Redirect is { } target
            ? Results.Redirect(target)
            : Results.Content($"<!doctype html><meta charset=utf-8><title>PIFA 21 sign-in</title><p>{WebUtility.HtmlEncode(step.Page)}</p>",
                "text/html; charset=utf-8", statusCode: step.Status);
}
