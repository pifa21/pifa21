using AntiRevival.Launcher;
using Xunit;

namespace AntiRevival.Launcher.Tests;

public sealed class HostAddressOverrideTests
{
    [Theory]
    [InlineData("10.0.0.12", "10.0.0.12")]
    [InlineData(" 149.106.245.194 ", "149.106.245.194")]
    public void AcceptsAndNormalizesValidIpv4(string input, string expected) =>
        Assert.Equal(expected, HostAddressOverride.Normalize(input));

    [Theory]
    [InlineData("")]
    [InlineData("not an address")]
    [InlineData("2001:db8::1")]
    [InlineData("127.0.0.1")]
    [InlineData("169.254.1.2")]
    [InlineData("224.0.0.1")]
    public void AllowsAnEmptyOptionalAddressAndRejectsUnusableAddresses(string input)
    {
        if (input.Length == 0)
            Assert.Null(HostAddressOverride.Normalize(input));
        else
            Assert.Throws<FormatException>(() => HostAddressOverride.Normalize(input));
    }

    [Fact]
    public void PreferredAddressMovesToFrontAndKeepsInviteFallbacks()
    {
        List<string> result = HostAddressOverride.Prioritize(
            ["10.0.0.12", "149.106.245.194", "10.0.0.12"], "149.106.245.194");

        Assert.Equal(new[] { "149.106.245.194", "10.0.0.12" }, result);
    }

    [Fact]
    public void NewPreferredAddressIsAddedWithoutDiscardingInviteAddresses()
    {
        List<string> result = HostAddressOverride.Prioritize(["10.0.0.12"], "149.106.245.194");

        Assert.Equal(new[] { "149.106.245.194", "10.0.0.12" }, result);
    }
}
