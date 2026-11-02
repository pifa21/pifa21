using Xunit;

namespace Aurora21.UltimateTeam.Tests.Api;

/// <summary>Every card added by add_card.py / the Card Maker: in the game data and the catalogue as made, with its portrait.</summary>
public sealed class CardMigrationsTests
{
    [Fact]
    public void EveryAddedCardIsInTheCatalogueWithItsDesignRatingAndPortrait()
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        var rows = CardMigrations.Rows;
        Assert.Equal(CardMigrations.Cards, rows.Count);
        foreach (var (id, rareflag, rating) in rows)
        {
            var card = rt.Game.Players.Find(id);
            Assert.True(card is not null, $"card {id} is not in the game data");
            Assert.Equal((rareflag, rating), (card!.Rareflag, card.Rating));
            Assert.True(card.Special && card.Bool("untradeable"));
            Assert.NotEqual(0, rt.Game.Cards.AttributeRecordVersion(id));
            var catalogue = rt.Game.InUnit(uow => uow.QueryAsync("""
                SELECT r.native_rareflag, p.rating FROM ultimateteam.item_definitions d
                JOIN ultimateteam.player_card_definitions p USING (definition_id) JOIN ultimateteam.card_types c ON c.card_type_id = p.card_type_id
                JOIN ultimateteam.native_rarities r ON r.native_rarity_id = c.native_rarity_id
                WHERE d.family_id = 1 AND d.native_resource_id = @id
                """, r => (r.GetInt64(0), r.GetInt32(1)), ("id", id)));
            Assert.Equal([(rareflag, rating)], catalogue);
            Assert.True(File.Exists(Path.Combine(TestRuntime.DataRoot, "custom-playerheads", $"p{id}.dds")), $"no portrait for {id}");
        }
    }
}
