using System.Text.Json.Nodes;
using Xunit;

namespace AntiRevival.Launcher.Tests;

/// <summary>
/// Two launchers on one PC: each writes only its own file, sees what the other holds while it runs, and never treats
/// an exited launcher's resources as in use. These are the rules that keep a second launcher from removing a running
/// host's router mappings or hosts entries (the 2026-10-15 03:30:35 incident).
/// </summary>
public sealed class InstanceRegistryTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "ar-registry-" + Guid.NewGuid().ToString("N"));
    private readonly HashSet<string> alive = ["100-1", "200-2"];

    private InstanceRegistry Launcher(string id) => new(directory, id, other => alive.Contains(other));

    public void Dispose() { try { Directory.Delete(directory, true); } catch (IOException) { } }

    [Fact]
    public void AnotherLaunchersClaimIsSeenWhileItRuns()
    {
        InstanceRegistry host = Launcher("100-1"), guest = Launcher("200-2");
        host.Claim(InstanceRegistry.HostsFifa21);
        host.Claim(InstanceRegistry.UpnpFifa21);
        Assert.True(guest.OthersHold(InstanceRegistry.HostsFifa21));
        Assert.Equal("100-1", guest.OtherHolder(InstanceRegistry.UpnpFifa21));
        Assert.False(host.OthersHold(InstanceRegistry.HostsFifa21));   // its own claim is not "another launcher's"
    }

    [Fact]
    public void ReleasingFreesTheResourceForOthers()
    {
        InstanceRegistry host = Launcher("100-1"), guest = Launcher("200-2");
        host.Claim(InstanceRegistry.HostsFifa21);
        host.Release(InstanceRegistry.HostsFifa21);
        Assert.False(guest.OthersHold(InstanceRegistry.HostsFifa21));
        host.Claim(InstanceRegistry.Fifa21Host);
        host.ReleaseAll();
        Assert.False(guest.OthersHold(InstanceRegistry.Fifa21Host));
        Assert.False(File.Exists(Path.Combine(directory, "100-1.json")));
    }

    [Fact]
    public void AnExitedLaunchersFileIsIgnoredAndRemoved()
    {
        InstanceRegistry crashed = Launcher("100-1"), next = Launcher("200-2");
        crashed.Claim(InstanceRegistry.HostsFifa21);
        alive.Remove("100-1");   // it crashed without releasing
        Assert.False(next.OthersHold(InstanceRegistry.HostsFifa21));
        Assert.False(File.Exists(Path.Combine(directory, "100-1.json")));
    }

    [Fact]
    public void GamePidsAreSeparatedPerLauncher()
    {
        InstanceRegistry host = Launcher("100-1"), guest = Launcher("200-2");
        host.Claim(InstanceRegistry.Fifa21GamePrefix + "4100");
        guest.Claim(InstanceRegistry.Fifa21GamePrefix + "5200");
        guest.Claim(InstanceRegistry.Fifa21SamePcGamePrefix + "5200");
        Assert.Equal([5200], host.OthersPids(InstanceRegistry.Fifa21GamePrefix));
        Assert.Equal([4100], guest.OthersPids(InstanceRegistry.Fifa21GamePrefix));
        Assert.Equal([5200], host.OthersPids(InstanceRegistry.Fifa21SamePcGamePrefix));
        Assert.Empty(guest.OthersPids(InstanceRegistry.Fifa21SamePcGamePrefix));
    }

    [Fact]
    public void LaunchersNeverWriteEachOthersFiles()
    {
        InstanceRegistry host = Launcher("100-1"), guest = Launcher("200-2");
        host.Claim(InstanceRegistry.HostsFifa21);
        guest.Claim(InstanceRegistry.HostsFifa21);
        guest.ReleaseAll();
        Assert.True(File.Exists(Path.Combine(directory, "100-1.json")));
        alive.Add("300-3");
        Assert.True(Launcher("300-3").OthersHold(InstanceRegistry.HostsFifa21));
    }

    // ---- router mappings recorded in a game's settings

    private static JsonObject Settings(string? owner)
    {
        var settings = new JsonObject { ["upnpMappings"] = new JsonArray(new JsonObject { ["protocol"] = "TCP", ["port"] = 44321 }) };
        if (owner is not null) settings["upnpOwner"] = owner;
        return settings;
    }

    [Fact]
    public void ASecondLauncherLeavesARunningHostsMappingsAlone()
    {
        InstanceRegistry host = Launcher("100-1"), second = Launcher("200-2");
        host.Claim(InstanceRegistry.UpnpFifa21);
        Assert.True(second.MappingsOwnedByOtherLive(Settings("100-1"), InstanceRegistry.UpnpFifa21));
    }

    [Fact]
    public void MappingsOfAnExitedLauncherAreCleanedUp()
    {
        InstanceRegistry second = Launcher("200-2");
        Assert.False(second.MappingsOwnedByOtherLive(Settings("999-9"), InstanceRegistry.UpnpFifa21));
    }

    [Fact]
    public void ALaunchersOwnLeftoverMappingsAreItsToClean()
    {
        Assert.False(Launcher("200-2").MappingsOwnedByOtherLive(Settings("200-2"), InstanceRegistry.UpnpFifa21));
    }

    [Fact]
    public void UnownedRecordsFromOlderBuildsAreKeptWhileAnotherLauncherHoldsMappings()
    {
        InstanceRegistry host = Launcher("100-1"), second = Launcher("200-2");
        Assert.False(second.MappingsOwnedByOtherLive(Settings(null), InstanceRegistry.UpnpFifa21));
        host.Claim(InstanceRegistry.UpnpFifa21);
        Assert.True(second.MappingsOwnedByOtherLive(Settings(null), InstanceRegistry.UpnpFifa21));
    }

    [Fact]
    public void RealProcessIdentityChecksTheStartTime()
    {
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        Assert.True(InstanceRegistry.IsProcessAlive(InstanceRegistry.IdOf(self.Id, self.StartTime)));
        Assert.False(InstanceRegistry.IsProcessAlive(InstanceRegistry.IdOf(self.Id, self.StartTime.AddSeconds(-5))));   // reused pid
        Assert.False(InstanceRegistry.IsProcessAlive("not-an-id"));
    }
}
