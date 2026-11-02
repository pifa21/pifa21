using Xunit;

namespace AntiRevival.Launcher.Tests;

public sealed class ServerAccountsTests
{
    [Fact]
    public void TheServersListKeepsOnlyValidUniqueNames()
    {
        var list = AccountProfiles.ParseServerList("""["Zizou", "zizou", "bad name", "x", 42, "HeftyBoy", "Ronaldo_9"]""");
        Assert.Equal(["Zizou", "Ronaldo_9"], list);   // case duplicates, spaces, short names, non-text and retired accounts dropped
    }

    [Fact]
    public void ABrokenListIsIgnored()
    {
        Assert.Empty(AccountProfiles.ParseServerList("not json"));
        Assert.Empty(AccountProfiles.ParseServerList("""{"accounts": ["Zizou"]}"""));
    }
}
