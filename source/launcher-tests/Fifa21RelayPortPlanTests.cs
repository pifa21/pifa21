using AntiRevival.Launcher;
using Xunit;

namespace AntiRevival.Launcher.Tests;

public sealed class Fifa21RelayPortPlanTests
{
    [Fact]
    public void FullForwardedRangeSupportsTenMatches()
    {
        var mapped = Enumerable.Range(31000, 20).ToHashSet();

        int end = Fifa21RelayPortPlan.ContiguousMappedEnd(31000, 31019, mapped);

        Assert.Equal(31019, end);
        Assert.Equal(10, Fifa21RelayPortPlan.MatchCapacity(31000, end));
    }

    [Theory]
    [InlineData(31002)]
    [InlineData(31003)]
    public void RejectedPortAfterFirstPairKeepsOneCompleteMatchSlot(int rejectedPort)
    {
        var mapped = Enumerable.Range(31000, 20).Where(port => port != rejectedPort).ToHashSet();

        int end = Fifa21RelayPortPlan.ContiguousMappedEnd(31000, 31019, mapped);

        Assert.Equal(31001, end);
        Assert.Equal(1, Fifa21RelayPortPlan.MatchCapacity(31000, end));
    }

    [Theory]
    [InlineData(31000)]
    [InlineData(31001)]
    public void RejectedPortInFirstPairLeavesNoInternetRelayCapacity(int rejectedPort)
    {
        var mapped = Enumerable.Range(31000, 20).Where(port => port != rejectedPort).ToHashSet();

        int end = Fifa21RelayPortPlan.ContiguousMappedEnd(31000, 31019, mapped);

        Assert.Equal(30999, end);
        Assert.Equal(0, Fifa21RelayPortPlan.MatchCapacity(31000, end));
    }

    [Fact]
    public void UnpairedTrailingPortDoesNotAddMatchCapacity()
    {
        var mapped = new HashSet<int> { 31000, 31001, 31002 };

        int end = Fifa21RelayPortPlan.ContiguousMappedEnd(31000, 31002, mapped);

        Assert.Equal(31001, end);
        Assert.Equal(1, Fifa21RelayPortPlan.MatchCapacity(31000, end));
    }
}
