using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AntiRevival.Launcher;

/// <summary>
/// The Admin Panel (3.0.1): the FIFA 21 server's operator panel, served on this PC's loopback only
/// (http://127.0.0.1:18448/panel/) and protected by administrator accounts (<c>--panel-admins</c>; passwords are stored
/// as salted PBKDF2 hashes in host\config\panel-admins.json, never in plain text).
/// <list type="bullet">
/// <item>While this PC hosts FIFA 21, the host server serves the panel.</item>
/// <item>Without hosting, <see cref="StartAdminServerAsync"/> starts the same server bound to 127.0.0.1 only: the same club
/// database and content, its game services reachable from this PC only, and no hosts-file, firewall or router changes.</item>
/// </list>
/// Both read and change the real host database, the one Host &amp; Play uses; there is no separate copy.
/// </summary>
internal sealed partial class Fifa21OnlineManager
{
    public const int AdminPanelPort = 18448;

    public static string AdminPanelUrl => $"http://127.0.0.1:{AdminPanelPort}/panel/";
    public string PanelAdminsPath => Path.Combine(HostHome, "config", "panel-admins.json");

    private Process? adminProcess;
    public bool IsAdminServerRunning => adminProcess is { HasExited: false };

    /// <summary>True while a server answers the panel port (the host server or the panel-only server).</summary>
    public static async Task<bool> AdminPanelAnswersAsync() => await NetProbe.IsTcpOpenAsync("127.0.0.1", AdminPanelPort, 700);

    /// <summary>
    /// Starts the panel-only server on the host database (no game ports). Refused while hosting or joined, because the host
    /// server already serves the panel and two servers must never open one database.
    /// </summary>
    public async Task StartAdminServerAsync()
    {
        if (IsAdminServerRunning) return;
        if (IsHostRunning) throw new InvalidOperationException("This PC is hosting FIFA 21: the Admin Panel is already available from the host.");
        if (!File.Exists(ServerExe)) throw new InvalidOperationException("The FIFA 21 server is missing from this launcher build.");
        if (await AdminPanelAnswersAsync())
            throw new InvalidOperationException($"Something already answers on port {AdminPanelPort}. If it is another Anti Revival launcher's host, open the panel from there.");
        StopOrphanHost();
        // The server binds its FIFA 21 services on 127.0.0.1 as well: refuse clearly if another program holds one.
        var busy = System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Select(endpoint => endpoint.Port).ToHashSet();
        string[] conflicts = TcpServices.Where(service => service.Port != 42230 && busy.Contains(service.Port)).Select(service => $"{service.Name} TCP {service.Port}").ToArray();
        if (conflicts.Length > 0)
            throw new InvalidOperationException("These ports are already used on this PC: " + string.Join(", ", conflicts) + ". Close that program (Settings → Fix Ports shows which), then start the Admin Panel again.");
        Directory.CreateDirectory(HostHome);
        Dictionary<string, string> env = ServerEnvironment();
        if (!File.Exists(Path.Combine(HostHome, "certs", "spring18-cert.pem")))
        {
            (int code, string output) = await RunServerCommandAsync(["generate-certs"], env, TimeSpan.FromSeconds(90));
            if (code != 0) throw new InvalidOperationException($"Certificate generation failed (exit {code}): {Tail(output, 3)}");
        }
        int databasePort = WriteHostConfig();
        string log = Path.Combine(LogsRoot, "admin-panel-server.log");
        Directory.CreateDirectory(LogsRoot);
        File.WriteAllText(log, $"[{DateTimeOffset.Now:O}] Starting the Admin Panel server (panel {AdminPanelPort}, PostgreSQL 127.0.0.1:{databasePort}){Environment.NewLine}");
        adminProcess = StartServer(
            ["serve", "--host", "127.0.0.1", "--lsx-mode", "off", "--player-identity-mode", "peer-ip",
             "--panel-api-port", AdminPanelPort.ToString(), "--panel-admins", PanelAdminsPath], env, log, null);
        Log($"Admin Panel server starting (PID {adminProcess.Id}) on the host database.");
        for (int waited = 0; waited < 180; waited++)
        {
            if (adminProcess.HasExited)
                throw new InvalidOperationException($"The Admin Panel server stopped during start-up (exit {SafeExit(adminProcess)}). {Tail(ReadShared(log), 3)}");
            if (await AdminPanelAnswersAsync())
            {
                Log($"Admin Panel ready at {AdminPanelUrl}");
                return;
            }
            await Task.Delay(1000);
        }
        await StopAdminServerAsync();
        throw new InvalidOperationException("The Admin Panel server did not answer within 3 minutes. See admin-panel-server.log.");
    }

    /// <summary>Stops the panel-only server and its database (never the host's: refused while hosting).</summary>
    public async Task StopAdminServerAsync()
    {
        if (adminProcess is null) return;
        if (adminProcess is { HasExited: false })
        {
            try { adminProcess.Kill(entireProcessTree: true); await adminProcess.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (Exception error) when (error is InvalidOperationException or Win32Exception or TimeoutException) { }
        }
        adminProcess = null;
        if (!IsHostRunning)
        {
            (int code, string output) = await RunServerCommandAsync(["postgres", "stop"], ServerEnvironment(), TimeSpan.FromSeconds(60));
            Log(code == 0 ? "Admin Panel server stopped; database stopped." : $"Admin Panel stopped; PostgreSQL stop returned {code}: {Tail(output, 2)}");
        }
    }
}
