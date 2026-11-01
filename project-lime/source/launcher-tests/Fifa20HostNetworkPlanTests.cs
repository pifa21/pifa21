using Xunit;

namespace AntiRevival.Launcher.Tests;

public sealed class Fifa20HostNetworkPlanTests
{
    [Fact]
    public void RelayAddsPublicFallbackAndBecomesAdvertisedAddressWhenRouterHasNoPublicPath()
    {
        Fifa20HostNetworkPlan plan = Fifa20HostNetworkPlan.AddRelay(
            "10.43.222.187", ["10.43.222.187"], directInternet: false, "203.0.113.40");

        Assert.Equal("203.0.113.40", plan.Primary);
        Assert.Equal(new[] { "10.43.222.187", "203.0.113.40" }, plan.Addresses);
        Assert.True(plan.Internet);
    }

    [Fact]
    public void RelayIsAnAlternateWhenRouterAlreadyProvidesDirectInternet()
    {
        Fifa20HostNetworkPlan plan = Fifa20HostNetworkPlan.AddRelay(
            "198.51.100.20", ["192.168.1.20", "198.51.100.20"], directInternet: true, "203.0.113.40");

        Assert.Equal("198.51.100.20", plan.Primary);
        Assert.Equal(new[] { "192.168.1.20", "198.51.100.20", "203.0.113.40" }, plan.Addresses);
        Assert.True(plan.Internet);
    }

    [Fact]
    public void RelayIsNotDuplicatedWhenItMatchesAnExistingAddress()
    {
        Fifa20HostNetworkPlan plan = Fifa20HostNetworkPlan.AddRelay(
            "192.168.1.20", ["192.168.1.20", "203.0.113.40"], directInternet: false, "203.0.113.40");

        Assert.Equal(new[] { "192.168.1.20", "203.0.113.40" }, plan.Addresses);
    }
}
