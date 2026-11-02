using Aurora21.UltimateTeam.Core.Services.Store;
using Xunit;

namespace Aurora21.UltimateTeam.Tests.Api;

/// <summary>Custom cards turned off in Anti Revival Tools (rules customCards.disabled) leave every pick that offered them.</summary>
public sealed class DisabledCustomCardsTests
{
    [Fact]
    public void DisabledCardsLeaveTheCustomPicksButStayCards()
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        var custom = rt.Game.Rules.Cards.CustomCards;
        var design = rt.Fut.Pools.Named(ResourcePools.CustomDesigns)!.First();
        var icon = rt.Fut.Pools.Named(ResourcePools.CustomIcons)!.First();
        custom.Disabled.UnionWith([design, icon]);
        try
        {
            Assert.DoesNotContain(design, rt.Fut.Pools.Named(ResourcePools.CustomDesigns)!);
            Assert.DoesNotContain(design, rt.Fut.Pools.Named(ResourcePools.CustomCards)!);
            Assert.DoesNotContain(icon, rt.Fut.Pools.Named(ResourcePools.CustomIcons)!);
            Assert.NotNull(rt.Game.Players.Find(design));          // owned copies keep their card
            Assert.True(rt.Game.Cards.IsGrantOnly(design));         // and only the Admin Panel can give one
        }
        finally
        {
            custom.Disabled.Clear();
        }
        Assert.Contains(design, rt.Fut.Pools.Named(ResourcePools.CustomDesigns)!);
    }
}
