using Aurora21.UltimateTeam.Core.Rules;

namespace Aurora21.UltimateTeam.Tests.Api;

/// <summary>
/// Cards added one at a time by database-setup/custom-cards/add_card.py (and the Card Maker tool): each is its own
/// embedded migration, <c>&lt;version&gt;-card-&lt;resourceId&gt;.sql</c>, adding one card. Count-based tests add these.
/// </summary>
internal static class CardMigrations
{
    private static IEnumerable<string> Texts()
    {
        var assembly = typeof(CardRules).Assembly;
        foreach (var name in assembly.GetManifestResourceNames().Where(n => System.Text.RegularExpressions.Regex.IsMatch(n, @"/\d{3}-card-\d+\.sql$")))
        {
            using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!);
            yield return reader.ReadToEnd();
        }
    }

    /// <summary>Every card these migrations add.</summary>
    public static int Cards => Texts().Count();

    /// <summary>(resource id, design rarity, rating) of each card, read from its design_cards row.</summary>
    public static IReadOnlyList<(long ResourceId, long Rareflag, int Rating)> Rows => Texts()
        .Select(text => System.Text.RegularExpressions.Regex.Match(text, @"\(1, (\d+), \d+, (\d+), \d+, \d+, \d+, (\d+),"))
        .Select(m => (long.Parse(m.Groups[1].Value), long.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value))).ToList();

    /// <summary>Those that join the Special Designs pick (rules customCards.designs).</summary>
    public static int Designs => Texts().Count(text => text.Contains("jsonb_build_array('customCards', 'designs'", StringComparison.Ordinal));
}
