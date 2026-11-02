using System.Text.Json.Nodes;
using Aurora21.UltimateTeam.Core.Rules;
using Xunit;

namespace Aurora21.UltimateTeam.Tests.Api;

/// <summary>Every card design imported by add_design.py (the Owner Console): its rarity and card type are in the catalogue and
/// FIFA's rarity tunables list its art.</summary>
public sealed class DesignMigrationsTests
{
    private static IEnumerable<long> Rarities()
    {
        var assembly = typeof(CardRules).Assembly;
        foreach (var name in assembly.GetManifestResourceNames())
        {
            var match = System.Text.RegularExpressions.Regex.Match(name, @"/\d{3}-design-(\d+)\.sql$");
            if (match.Success) yield return long.Parse(match.Groups[1].Value);
        }
    }

    [Fact]
    public void EveryImportedDesignIsARarityWithItsCardTypeAndArt()
    {
        var rarities = Rarities().ToList();
        if (rarities.Count == 0) return;   // nothing imported yet
        using var rt = TestRuntime.Create(marketTarget: 0);
        var tunables = JsonNode.Parse(File.ReadAllText(Path.Combine(TestRuntime.DataRoot, "contentfifa", "fut", "items", "images",
            "backgrounds", "itemBGs", "futitemraritytunables.json")))!["rarities"]!.AsArray();
        foreach (var rarity in rarities)
        {
            var types = rt.Game.InUnit(uow => uow.QueryAsync("""
                SELECT t.is_special FROM ultimateteam.card_types t JOIN ultimateteam.native_rarities r ON r.native_rarity_id = t.native_rarity_id
                WHERE r.native_rareflag = @rarity
                """, r => r.GetBoolean(0), ("rarity", rarity)));
            Assert.True(types.Count == 1 && types[0], $"design {rarity} has no special card type");
            var entry = tunables.OfType<JsonObject>().SingleOrDefault(r => (long)r["id"]! == rarity);
            Assert.True(entry is not null, $"design {rarity} is not in futitemraritytunables.json");
            var folder = Path.Combine(TestRuntime.DataRoot, "contentfifa", "fut", "items", "images", "backgrounds", "itemBGs", (string)entry!["guid"]!);
            Assert.All(new[] { "s", "c", "e", "j" }, size => Assert.True(File.Exists(Path.Combine(folder, $"cards_bg_{size}_1_{rarity}_0.dds"))));
        }
    }
}
