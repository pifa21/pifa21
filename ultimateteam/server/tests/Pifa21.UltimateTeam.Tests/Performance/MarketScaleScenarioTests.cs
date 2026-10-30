using Xunit;

namespace Pifa21.UltimateTeam.Tests.Performance;

public sealed class MarketScaleScenarioTests
{
    [Fact]
    public async Task StoredAndVirtualMarketsReachThePlannedSizeAndVirtualListingsStayStable()
    {
        var report = await MarketScaleScenario.RunAsync(1500, 1, "synthetic-current-schema", cardLimit: 300, virtualScale: 2);
        Assert.True(report["passed"]!.GetValue<bool>());
        var stored = report["stored"]!.AsObject();
        Assert.Equal(0, stored["currentPathRefusedCards"]!.GetValue<int>());
        Assert.Equal(1500, stored["activeListings"]!.GetValue<long>());
        Assert.Equal(9, stored["routeSearches"]!.AsArray().Count);
        Assert.All(stored["turnoverCycles"]!.AsArray(), cycle => Assert.Equal(cycle!["expired"]!.GetValue<int>(), (int)cycle["replaced"]!.GetValue<long>()));
        var virtualMarket = report["virtual"]!.AsObject();
        Assert.Equal(1500, virtualMarket["listings"]!.GetValue<int>());
        Assert.True(virtualMarket["samePageAtSameInstant"]!.GetValue<bool>());
        Assert.InRange(virtualMarket["listingsStillLiveAfter30Min"]!.GetValue<int>(), 1, 1499);
        Assert.Equal(virtualMarket["listingsStillLiveAfter30Min"]!.GetValue<int>(), virtualMarket["keptIdAndPrices"]!.GetValue<int>());
        // The paged query finds the AI listings too; its total is capped at 1,000.
        Assert.Equal(1000, stored["pagedQueryOnly"]![0]!["matches"]!.GetValue<long>());
        // The unfiltered search: the route's total stops at listings.searchTotalLimit (1,000); the virtual market counts all.
        Assert.Equal(1000, stored["routeSearches"]![0]!["matches"]!.GetValue<long>());
        Assert.Equal(1500, virtualMarket["searches"]![0]!["matches"]!.GetValue<long>());
    }
}
