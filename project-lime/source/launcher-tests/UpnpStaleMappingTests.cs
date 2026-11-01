using System.Net;
using System.Net.Sockets;
using System.Reflection;
using Xunit;

namespace AntiRevival.Launcher.Tests;

/// <summary>
/// A friend's Host & Play warned "TCP 42230 is already forwarded to 192.168.1.82" (2026-10-17): an Anti Revival mapping
/// left by a crashed session at the PC's old address. Such a mapping is now removed when no host answers there; a live
/// host's or another program's mapping is still left alone. Uses a fake router on localhost.
/// </summary>
public sealed class UpnpStaleMappingTests
{
    private static readonly UpnpGateway.Mapping Redirector = new("TCP", 42230);

    private static (UpnpGateway Gateway, List<string> Actions, HttpListener Router) FakeRouter(string description)
    {
        int port = FreePort();
        var listener = new HttpListener();
        listener.Prefixes.Add($"http://localhost:{port}/");
        listener.Start();
        var actions = new List<string>();
        _ = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                HttpListenerContext context;
                try { context = await listener.GetContextAsync(); } catch { return; }
                string action = context.Request.Headers["SOAPAction"]!.Split('#')[1].Trim('"');
                lock (actions) actions.Add(action);
                string reply = action == "GetSpecificPortMappingEntry"
                    ? $"<NewInternalClient>127.0.0.1</NewInternalClient><NewPortMappingDescription>{description}</NewPortMappingDescription>" : "";
                byte[] bytes = System.Text.Encoding.UTF8.GetBytes(reply);
                await context.Response.OutputStream.WriteAsync(bytes);
                context.Response.Close();
            }
        });
        var gateway = (UpnpGateway)typeof(UpnpGateway).GetConstructors(BindingFlags.NonPublic | BindingFlags.Instance)[0].Invoke(
            [new List<(string, string)> { ($"http://localhost:{port}/ctl", "urn:schemas-upnp-org:service:WANIPConnection:1") }, IPAddress.Parse("192.0.2.10"), "Fake router"]);
        return (gateway, actions, listener);
    }

    private static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    [Fact]
    public async Task OurMappingWithNoHostBehindItIsRemoved()
    {
        var (gateway, actions, router) = FakeRouter("Anti Revival FIFA 21");
        using (router)
        {
            Assert.True(await gateway.RemoveStaleMappingAsync(Redirector, "127.0.0.1", FreePort()));
            Assert.Contains("DeletePortMapping", actions);
        }
    }

    [Fact]
    public async Task OurMappingWithALiveHostIsLeftAlone()
    {
        var host = new TcpListener(IPAddress.Loopback, 0);
        host.Start();
        var (gateway, actions, router) = FakeRouter("Anti Revival FIFA 21");
        using (router)
        {
            Assert.False(await gateway.RemoveStaleMappingAsync(Redirector, "127.0.0.1", ((IPEndPoint)host.LocalEndpoint).Port));
            Assert.DoesNotContain("DeletePortMapping", actions);
        }
        host.Stop();
    }

    [Fact]
    public async Task AnotherProgramsMappingIsLeftAlone()
    {
        var (gateway, actions, router) = FakeRouter("uTorrent");
        using (router)
        {
            Assert.False(await gateway.RemoveStaleMappingAsync(Redirector, "127.0.0.1", FreePort()));
            Assert.DoesNotContain("DeletePortMapping", actions);
        }
    }
}
