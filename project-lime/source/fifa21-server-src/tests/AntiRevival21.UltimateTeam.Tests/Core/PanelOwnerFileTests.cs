using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Aurora21.UltimateTeam.Server.Panel;
using Xunit;

namespace Aurora21.UltimateTeam.Tests.Core;

/// <summary>The owner changes the Admin Panel sign-in from Anti Revival Tools: a file with the new name and PBKDF2 hash.</summary>
public sealed class PanelOwnerFileTests
{
    private static string WriteOwner(string name, string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, 210_000, HashAlgorithmName.SHA256, 32);
        var path = Path.Combine(Path.GetTempPath(), "panel-owner-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, new JsonObject { ["name"] = name, ["salt"] = Convert.ToBase64String(salt), ["hash"] = Convert.ToBase64String(hash) }.ToJsonString());
        return path;
    }

    [Fact]
    public void TheOwnersNewNameAndPasswordSignInAndTheOldOnesDoNot()
    {
        var path = WriteOwner("owner2", "a new password 9");
        try
        {
            var admins = new PanelAdmins("", path);
            var now = DateTimeOffset.UtcNow;
            var signedIn = admins.SignIn("owner2", "a new password 9", now);
            Assert.NotNull(signedIn.Session);
            Assert.Equal("owner2", admins.List().Single().Name);
            Assert.NotNull(admins.Find(signedIn.Token, now));
            Assert.Null(admins.SignIn("kevin", "a new password 9", now).Session);
            Assert.Null(admins.SignIn("owner2", "wrong", now).Session);

            File.WriteAllText(path, File.ReadAllText(WriteOwner("owner3", "another 7")));   // changed again: old sessions end
            Assert.Null(admins.Find(signedIn.Token, now));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void ABrokenOwnerFileFallsBackToTheBuiltInAdministrator()
    {
        var path = Path.Combine(Path.GetTempPath(), "panel-owner-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, """{"name": "x y", "salt": "nope", "hash": ""}""");
        try { Assert.Equal(PanelAdmins.OwnerName, new PanelAdmins("", path).List().Single().Name); }
        finally { File.Delete(path); }
    }
}
