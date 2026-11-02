using Aurora21.UltimateTeam.Core.Config;
using System.Text.Json.Nodes;
using Aurora21.UltimateTeam.Core.Data.Repositories;
using Aurora21.UltimateTeam.Core.Sessions;
using Aurora21.UltimateTeam.Server.Access;
using Aurora21.UltimateTeam.Server.Panel;
using Aurora21.UltimateTeam.Tests.Api;
using Xunit;

namespace Aurora21.UltimateTeam.Tests.Core;

/// <summary>
/// The operator panel's one administrator (Anti Revival, owner 2026-10-17): only kevin signs in, checked on the server;
/// nothing but sign-in answers without a session; any administrators file is ignored and no administrator can be added or
/// removed; wrong passwords lock sign-in; every change and sign-in is audited without the password; the shipped server
/// holds only the password's hash. Plus the Matches route.
/// </summary>
public sealed partial class OperatorPanelTests
{
    private const string OwnerPassword = "kevinadmin";

    private async Task<(Setup Setup, PanelAdmins Admins)> CreateAdminAsync()
    {
        var runtime = TestRuntime.Create();
        using (await runtime.Game.ForPlayerAsync(PlayerIdentity.Of(DiscordId))) { }
        var registry = new PlayerRegistry(runtime.Fut, new PlayerRegistryOptions(), shared: true);
        var sessions = new NativeSessions(runtime.Game.Config.NativeAuth);
        var access = await PlayerAccess.LoadAsync(runtime.Game.UnitOfWork, CancellationToken.None);
        var issuer = new LaunchIssuer(null, sessions, access, new DiscordRoles(Discord), new PlayerPresence());
        Directory.CreateDirectory(_logs);
        // A file from 3.0.1 naming another administrator: ignored now.
        var file = Path.Combine(_logs, "panel-admins.json");
        File.WriteAllText(file, new JsonObject
        {
            ["admins"] = new JsonArray(new JsonObject
            {
                ["name"] = "owner", ["role"] = "admin", ["iterations"] = 1,
                ["salt"] = "AAAAAAAAAAAAAAAAAAAAAA==", ["hash"] = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=",
            }),
        }.ToJsonString());
        var admins = new PanelAdmins(file);
        var panel = new OperatorPanel(runtime.Game, registry, issuer, null, new OperatorPanelOptions { LogsDirectory = _logs, Admins = admins });
        return (new Setup(runtime, registry, panel, issuer, sessions), admins);
    }

    private static string? CookieOf(Microsoft.AspNetCore.Http.IHeaderDictionary headers) =>
        headers.SetCookie.ToString() is { } cookie && cookie.StartsWith(PanelAdmins.CookieName + "=", StringComparison.Ordinal)
            ? cookie.Split(';')[0] : null;

    private static string Login(string name, string password) => new JsonObject { ["name"] = name, ["password"] = password }.ToJsonString();

    private static async Task<string> SignInAsync(OperatorPanel panel, string name, string password)
    {
        var reply = await Send(panel, "POST", "/panel/api/login", Login(name, password));
        Assert.True(reply.Status == 200, reply.Body);
        return CookieOf(reply.Headers) ?? throw new InvalidOperationException("no session cookie");
    }

    [Fact]
    public async Task OnlyKevinSignsInAndNothingElseAnswersWithoutASession()
    {
        var (setup, _) = await CreateAdminAsync();
        using (setup)
        {
            var session = await Send(setup.Panel, "GET", "/panel/api/session");
            Assert.Equal(401, session.Status);
            Assert.Equal("password", session.Json!["mode"]!.GetValue<string>());
            foreach (var path in new[] { "/panel/api/dashboard", "/panel/api/players", "/panel/api/matches", "/panel/api/audit", "/panel/api/packs/catalog" })
                Assert.Equal(401, (await Send(setup.Panel, "GET", path)).Status);
            Assert.Equal(401, (await Send(setup.Panel, "PATCH", "/panel/api/players/1", new JsonObject { ["coinsDelta"] = 1 }.ToJsonString())).Status);

            // Any other name, kevin with another password, and the administrator in the old file: all refused (four, below
            // the lockout of five).
            foreach (var (name, password) in new[] { ("owner", "anything"), ("kevin", "kevinadmin2"), ("rageed", OwnerPassword), ("admin", OwnerPassword) })
            {
                var wrong = await Send(setup.Panel, "POST", "/panel/api/login", Login(name, password));
                Assert.Equal(401, wrong.Status);
                Assert.Null(CookieOf(wrong.Headers));
            }
            var cookie = await SignInAsync(setup.Panel, "KEVIN", OwnerPassword);   // the name is case-insensitive
            var headers = new[] { ("Cookie", cookie) };
            var me = await Send(setup.Panel, "GET", "/panel/api/session", headers: headers);
            Assert.Equal(200, me.Status);
            Assert.Equal(("kevin", "admin"), (me.Json!["name"]!.GetValue<string>(), me.Json["role"]!.GetValue<string>()));
            Assert.Equal(200, (await Send(setup.Panel, "GET", "/panel/api/dashboard", headers: headers)).Status);
            Assert.Equal(200, (await Send(setup.Panel, "GET", "/panel/api/players", headers: headers)).Status);

            // A forged or signed-out cookie is refused.
            Assert.Equal(401, (await Send(setup.Panel, "GET", "/panel/api/dashboard", headers: [("Cookie", PanelAdmins.CookieName + "=forged")])).Status);
            Assert.Equal(200, (await Send(setup.Panel, "POST", "/panel/api/logout", headers: headers)).Status);
            Assert.Equal(401, (await Send(setup.Panel, "GET", "/panel/api/dashboard", headers: headers)).Status);
        }
    }

    [Fact]
    public async Task KevinsChangesAreAuditedWithoutThePassword()
    {
        var (setup, _) = await CreateAdminAsync();
        using (setup)
        {
            var admin = new[] { ("Cookie", await SignInAsync(setup.Panel, "kevin", OwnerPassword)) };
            var persona = (await Send(setup.Panel, "GET", "/panel/api/players", headers: admin)).Json!["players"]!.AsArray()[0]!["id"]!.GetValue<long>();
            long Credits() => setup.Runtime.Game.InUnit(uow => uow.ScalarAsync<long>("SELECT credits FROM ultimateteam.clubs ORDER BY id LIMIT 1"));
            var before = Credits();
            var changed = await Send(setup.Panel, "PATCH", $"/panel/api/players/{persona}", new JsonObject { ["coinsDelta"] = 500 }.ToJsonString(), headers: admin);
            Assert.True(changed.Status == 200, changed.Body);
            Assert.Equal(before + 500, Credits());

            var audit = await Send(setup.Panel, "GET", "/panel/api/audit", headers: admin);
            Assert.Equal(200, audit.Status);
            var rows = audit.Json!["rows"]!.AsArray().OfType<JsonObject>().ToList();
            Assert.Contains(rows, row => row["action"]!.GetValue<string>().StartsWith("PATCH /panel/api/players/") && row["status"]!.GetValue<int>() == 200 && row["admin"]!.GetValue<string>() == "kevin");
            Assert.Contains(rows, row => row["action"]!.GetValue<string>() == "sign-in" && row["admin"]!.GetValue<string>() == "kevin");
            Assert.DoesNotContain(OwnerPassword, File.ReadAllText(Path.Combine(_logs, "panel-audit.jsonl")));
            var history = setup.Runtime.Game.InUnit(uow => uow.QueryAsync("SELECT requested_by FROM ultimateteam.panel_edits ORDER BY id DESC LIMIT 1", r => r.GetString(0))).Single();
            Assert.StartsWith("panel kevin @ ", history);
        }
    }

    [Fact]
    public async Task RepeatedWrongPasswordsLockSignInForAMinute()
    {
        var (setup, _) = await CreateAdminAsync();
        using (setup)
        {
            for (var attempt = 0; attempt < 5; attempt++)
                Assert.Equal(401, (await Send(setup.Panel, "POST", "/panel/api/login", Login("kevin", "wrong"))).Status);
            var locked = await Send(setup.Panel, "POST", "/panel/api/login", Login("kevin", OwnerPassword));
            Assert.Equal(429, locked.Status);
            Assert.Null(CookieOf(locked.Headers));
        }
    }

    [Fact]
    public void TheAdministratorIsFixedAndTheServerHoldsOnlyItsHash()
    {
        Directory.CreateDirectory(_logs);
        var file = Path.Combine(_logs, "admins-file-test.json");
        var admins = new PanelAdmins(file);
        Assert.Throws<ArgumentException>(() => admins.Set("other", "long enough password", PanelRole.Admin));
        Assert.Throws<ArgumentException>(() => admins.Set("kevin", "a new password", PanelRole.Admin));
        Assert.Throws<ArgumentException>(() => admins.Remove("kevin"));
        Assert.False(File.Exists(file));
        Assert.Equal([("kevin", PanelRole.Admin)], admins.List());
        Assert.NotNull(admins.SignIn("kevin", OwnerPassword, DateTimeOffset.UtcNow).Session);
        Assert.Null(admins.SignIn("kevin", null, DateTimeOffset.UtcNow).Session);
        // The command line refuses too.
        Assert.NotEqual(0, PanelAdminCommand.Run(["set", "other"], file, "admin"));
        Assert.NotEqual(0, PanelAdminCommand.Run(["remove", "kevin"], file, null));
        // The shipped server never contains the password itself, in any encoding.
        var bytes = File.ReadAllBytes(typeof(PanelAdmins).Assembly.Location);
        foreach (var encoded in new[] { System.Text.Encoding.UTF8.GetBytes(OwnerPassword), System.Text.Encoding.Unicode.GetBytes(OwnerPassword) })
            Assert.Equal(-1, bytes.AsSpan().IndexOf(encoded));
    }

    [Fact]
    public async Task MatchesListsRecordedHistoryWithFiltersAndCanRemoveOneRow()
    {
        var (setup, _) = await CreateAdminAsync();
        using (setup)
        {
            var admin = new[] { ("Cookie", await SignInAsync(setup.Panel, "kevin", OwnerPassword)) };
            setup.Runtime.Game.InUnit(uow => uow.ExecuteAsync("""
                UPDATE ultimateteam.clubs SET display_name = 'regeed' WHERE id = (SELECT min(id) FROM ultimateteam.clubs);
                INSERT INTO ultimateteam.match_history(club_id, match_key, played_at, mode, end_reason, goals_for, goals_against, outcome)
                SELECT min(id), k, 1000 + n, m, 'WIN', g, 0, o FROM ultimateteam.clubs,
                    (VALUES ('a', 1, 'rivals', 2, 'win'), ('b', 2, 'weekend_league', 1, 'win'), ('c', 3, 'rivals', 0, 'draw')) v(k, n, m, g, o)
                GROUP BY k, n, m, g, o
                """));
            var all = await Send(setup.Panel, "GET", "/panel/api/matches", headers: admin);
            Assert.Equal(200, all.Status);
            Assert.Equal(3, all.Json!["total"]!.GetValue<long>());
            var rivals = await Send(setup.Panel, "GET", "/panel/api/matches?mode=rivals&account=regeed", headers: admin);
            Assert.Equal(2, rivals.Json!["total"]!.GetValue<long>());
            Assert.Equal(400, (await Send(setup.Panel, "GET", "/panel/api/matches?mode=nonsense", headers: admin)).Status);
            var totals = all.Json["totals"]!.AsArray().OfType<JsonObject>().Single(t => t["mode"]!.GetValue<string>() == "rivals");
            Assert.Equal((2L, 1L, 1L), (totals["played"]!.GetValue<long>(), totals["won"]!.GetValue<long>(), totals["drawn"]!.GetValue<long>()));
            var id = all.Json["rows"]!.AsArray()[0]!["id"]!.GetValue<long>();
            Assert.Equal(200, (await Send(setup.Panel, "DELETE", $"/panel/api/matches/{id}", headers: admin)).Status);
            Assert.Equal(404, (await Send(setup.Panel, "DELETE", $"/panel/api/matches/{id}", headers: admin)).Status);
            Assert.Equal(2, (await Send(setup.Panel, "GET", "/panel/api/matches", headers: admin)).Json!["total"]!.GetValue<long>());
        }
    }
}
