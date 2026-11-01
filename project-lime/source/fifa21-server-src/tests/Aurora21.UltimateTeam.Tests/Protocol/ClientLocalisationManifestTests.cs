using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Aurora21.UltimateTeam.Core.Rules;
using Aurora21.UltimateTeam.Server.Http;
using Aurora21.UltimateTeam.Tests.Api;
using Xunit;

namespace Aurora21.UltimateTeam.Tests.Protocol;

public sealed class ClientLocalisationManifestTests
{
    [Fact]
    public void CombinedManifestPreservesPlaceholdersAndInvalidatesLeaderboardOnlyCache()
    {
        var manifest = LeaderboardUiManifest.Build(GameRules.Load(TestRuntime.DataRoot));
        var languages = manifest["languages"]!.AsArray().Select(n => n!.GetValue<string>()).Order().ToArray();
        var edits = manifest["textEdits"]!.AsArray().OfType<JsonObject>().ToDictionary(e => e["stringId"]!.GetValue<string>());
        var addition = Assert.Single(manifest["textAdditions"]!.AsArray());
        Assert.Equal("FUT_STORE_CAT_KITS_NAME", addition!["stringId"]!.GetValue<string>());
        Assert.Equal("TOKENS", addition["target"]!.GetValue<string>());
        // Anti Revival (owner, 2026-10-17): no client text renames FIFA Points (the old edits named them "Aurora Tokens").
        Assert.Empty(edits);
        Assert.DoesNotContain("FUT_Champions_TopX_upper", edits.Keys);
        Assert.DoesNotContain("FUT_SQUADBATTLE_TOP100_TAB", edits.Keys);
        var revision = manifest["revision"]!.GetValue<string>();
        manifest.Remove("revision");
        static string Hash(JsonObject value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value.ToJsonString()))).ToLowerInvariant();
        Assert.Equal(revision, Hash(manifest));
        manifest.Remove("textEdits");
        Assert.NotEqual(revision, Hash(manifest));
    }
}
