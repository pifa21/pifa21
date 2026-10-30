using System.Text;
using System.Text.Json.Nodes;
using Pifa21.UltimateTeam.Core.Services.Auth;
using Pifa21.UltimateTeam.Tests.Api;
using Xunit;

namespace Pifa21.UltimateTeam.Tests.Core;

/// <summary>
/// <c>POST /connect/token</c> in the shape FIFA 21 sends it: every parameter, including a scope, in the query string with an empty
/// body (observed on the hosted server, native-hosting-investigation.md), the form-body shape accepted before, and the
/// <c>refresh_token</c> renewal FIFA sends once the token expires.
/// </summary>
public sealed class LocalAuthTokenTests
{
    private static readonly Dictionary<string, string> NoHeaders = new();
    private static readonly Dictionary<string, string> FormHeaders = new() { ["content-type"] = "application/x-www-form-urlencoded; charset=UTF-8" };

    private static string Query(string? code = null, string? clientId = null, string? scope = "basic.identity offline signin basic.entitlement basic.persona",
        string? extra = null)
    {
        var fields = new List<string>
        {
            "client_id=" + Uri.EscapeDataString(clientId ?? LocalAuthService.SdkClientId),
            "client_secret=",
            "code=" + Uri.EscapeDataString(code ?? LocalAuthService.AuthCode),
            "grant_type=authorization_code",
            "redirect_uri=" + Uri.EscapeDataString("http://127.0.0.1:8090/ultimateteam/callback"),
        };
        if (scope is not null) fields.Add("scope=" + Uri.EscapeDataString(scope));
        if (extra is not null) fields.Add(extra);
        return string.Join('&', fields);
    }

    private static (int Status, JsonObject Json) Post(TestRuntime rt, string query, string body = "", IReadOnlyDictionary<string, string>? headers = null)
    {
        var response = rt.Fut.Auth.Handle("POST", "/connect/token", query, headers ?? NoHeaders, Encoding.UTF8.GetBytes(body));
        return (response.Status, JsonNode.Parse(response.Body)!.AsObject());
    }

    [Fact]
    public void TheQueryStringShapeFifaSendsGetsTheLocalToken()
    {
        using var rt = TestRuntime.Create();
        var (status, json) = Post(rt, Query());
        Assert.Equal(200, status);
        Assert.Equal(LocalAuthService.AccessToken, (string?)json["access_token"]);
        Assert.Equal("Bearer", (string?)json["token_type"]);
        Assert.Equal(3600, (int?)json["expires_in"]);
        Assert.Equal(LocalAuthService.RefreshToken, (string?)json["refresh_token"]);
        Assert.Equal(200, Post(rt, Query(scope: null)).Status);
    }

    [Fact]
    public void TheFormBodyShapeStillWorks()
    {
        using var rt = TestRuntime.Create();
        Assert.Equal(200, Post(rt, "", Query(), FormHeaders).Status);
        Assert.Equal("invalid_request", (string?)Post(rt, "", Query()).Json["error"]);
    }

    [Fact]
    public void TheQueryStringShapeKeepsEveryOtherCheck()
    {
        using var rt = TestRuntime.Create();
        Assert.Equal((400, "invalid_grant"), Result(Post(rt, Query(code: "someone-elses-code"))));
        Assert.Equal((400, "invalid_client"), Result(Post(rt, Query(clientId: "another-client"))));
        Assert.Equal((400, "invalid_client"), Result(Post(rt, Query().Replace("client_secret=", "client_secret=x", StringComparison.Ordinal))));
        Assert.Equal((400, "unsupported_grant_type"), Result(Post(rt, Query().Replace("authorization_code", "password", StringComparison.Ordinal))));
        Assert.Equal((400, "invalid_request"), Result(Post(rt, Query(extra: "refresh_token=" + LocalAuthService.RefreshToken))));
        Assert.Equal((400, "invalid_request"), Result(Post(rt, Query(extra: "unknown=1"))));
        Assert.Equal((400, "invalid_request"), Result(Post(rt, Query(extra: "scope=twice"))));
        Assert.Equal((400, "invalid_request"), Result(Post(rt, Query().Replace("8090", "8091", StringComparison.Ordinal))));
        // Parameters in both places, an oversized query, a GET and a bearer header are refused.
        Assert.Equal((400, "invalid_request"), Result(Post(rt, Query(), Query(), FormHeaders)));
        Assert.Equal((400, "invalid_request"), Result(Post(rt, Query(scope: new string('s', 5000)))));
        var get = rt.Fut.Auth.Handle("GET", "/connect/token", Query(), NoHeaders, []);
        Assert.Equal(400, get.Status);
        var bearer = rt.Fut.Auth.Handle("POST", "/connect/token", Query(), new Dictionary<string, string> { ["authorization"] = "Bearer x" }, []);
        Assert.Equal("invalid_client", (string?)JsonNode.Parse(bearer.Body)!["error"]);
    }

    /// <summary>The renewal FIFA 21 sends when <c>expires_in</c> runs out (observed on the hosted server, 2026-10-29).</summary>
    private static string Refresh(string? token = null, string? extra = null) => string.Join('&', new[]
    {
        "client_id=" + Uri.EscapeDataString(LocalAuthService.SdkClientId),
        "client_secret=",
        "grant_type=refresh_token",
        "refresh_token=" + Uri.EscapeDataString(token ?? LocalAuthService.RefreshToken),
        "scope=",
    }.Concat(extra is null ? [] : [extra]));

    [Fact]
    public void TheRefreshFifaSendsGetsTheLocalTokenAgain()
    {
        using var rt = TestRuntime.Create();
        var (status, json) = Post(rt, Refresh());
        Assert.Equal(200, status);
        Assert.Equal(LocalAuthService.AccessToken, (string?)json["access_token"]);
        Assert.Equal(3600, (int?)json["expires_in"]);
        Assert.Equal(LocalAuthService.RefreshToken, (string?)json["refresh_token"]);
        Assert.Equal(200, Post(rt, "", Refresh(), FormHeaders).Status);
    }

    [Fact]
    public void ARefreshKeepsTheClientChecksAndNeedsTheIssuedToken()
    {
        using var rt = TestRuntime.Create();
        Assert.Equal((400, "invalid_grant"), Result(Post(rt, Refresh(token: "someone-elses-token"))));
        Assert.Equal((400, "invalid_grant"), Result(Post(rt, Refresh().Replace("&refresh_token=" + LocalAuthService.RefreshToken, "", StringComparison.Ordinal))));
        Assert.Equal((400, "invalid_client"), Result(Post(rt, Refresh().Replace(LocalAuthService.SdkClientId, "another-client", StringComparison.Ordinal))));
        Assert.Equal((400, "invalid_client"), Result(Post(rt, Refresh().Replace("client_secret=", "client_secret=x", StringComparison.Ordinal))));
        // A refresh carries no authorization code or redirect.
        Assert.Equal((400, "invalid_request"), Result(Post(rt, Refresh(extra: "code=" + LocalAuthService.AuthCode))));
        Assert.Equal((400, "invalid_request"), Result(Post(rt, Refresh(extra: "redirect_uri=x"))));
        Assert.Equal((400, "invalid_request"), Result(Post(rt, Refresh(), Refresh(), FormHeaders)));
    }

    private static (int, string?) Result((int Status, JsonObject Json) response) => (response.Status, (string?)response.Json["error"]);
}
