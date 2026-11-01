using System.Net;
using System.Runtime.InteropServices;

namespace AntiRevival.Launcher;

/// <summary>
/// Read-only lookups in Windows' IPv4 TCP and UDP tables (GetExtendedTcpTable / GetExtendedUdpTable with owner process
/// ids). With two FIFA 21 games on one PC, both reach the same 127.0.0.1 endpoints (the hosts file and the game's ports
/// are PC-wide); the owner of a local connection tells the forwarder which game, and so which player, it belongs to.
/// </summary>
internal static class LocalConnections
{
    public sealed record TcpRow(IPEndPoint Local, IPEndPoint Remote, int State, int Pid);

    private const int AfInet = 2, TcpTableOwnerPidAll = 5, UdpTableOwnerPid = 1;
    public const int StateEstablished = 5;

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool order, int af, int tableClass, uint reserved);

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedUdpTable(IntPtr table, ref int size, bool order, int af, int tableClass, uint reserved);

    private static int Port(uint raw) => (int)(((raw & 0xFF) << 8) | ((raw >> 8) & 0xFF));

    private static List<uint[]> Rows(Func<IntPtr, int, uint> read, int columns)
    {
        // A growing buffer: the call fails with ERROR_INSUFFICIENT_BUFFER until it fits.
        for (int size = 1 << 16; size <= 1 << 24; size <<= 2)
        {
            IntPtr buffer = Marshal.AllocHGlobal(size);
            try
            {
                if (read(buffer, size) != 0) continue;
                int count = Marshal.ReadInt32(buffer);
                var rows = new List<uint[]>(count);
                for (int i = 0; i < count; i++)
                {
                    var row = new uint[columns];
                    for (int c = 0; c < columns; c++) row[c] = (uint)Marshal.ReadInt32(buffer, 4 + (i * columns + c) * 4);
                    rows.Add(row);
                }
                return rows;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        return [];
    }

    public static List<TcpRow> Tcp() => Rows((buffer, size) => GetExtendedTcpTable(buffer, ref size, false, AfInet, TcpTableOwnerPidAll, 0), 6)
        .Select(r => new TcpRow(new IPEndPoint(new IPAddress(r[1]), Port(r[2])), new IPEndPoint(new IPAddress(r[3]), Port(r[4])), (int)r[0], (int)r[5]))
        .ToList();

    /// <summary>The process that owns the client side of a local TCP connection (<paramref name="client"/> → <paramref name="server"/>), or 0.</summary>
    public static int TcpOwner(IPEndPoint client, IPEndPoint server)
    {
        IPEndPoint local = V4(client), remote = V4(server);
        return Tcp().FirstOrDefault(row => row.Local.Equals(local) && row.Remote.Equals(remote))?.Pid ?? 0;
    }

    /// <summary>The IPv4 form of an endpoint (a dual-mode socket reports IPv4 peers as ::ffff:a.b.c.d).</summary>
    private static IPEndPoint V4(IPEndPoint endpoint) =>
        endpoint.Address.IsIPv4MappedToIPv6 ? new IPEndPoint(endpoint.Address.MapToIPv4(), endpoint.Port) : endpoint;

    /// <summary>The process that owns the UDP socket bound to <paramref name="port"/> on loopback or any address, or 0.</summary>
    public static int UdpOwner(IPEndPoint client)
    {
        client = V4(client);
        foreach (uint[] row in Rows((buffer, size) => GetExtendedUdpTable(buffer, ref size, false, AfInet, UdpTableOwnerPid, 0), 3))
        {
            var address = new IPAddress(row[0]);
            if (Port(row[1]) == client.Port && (address.Equals(client.Address) || address.Equals(IPAddress.Any))) return (int)row[2];
        }
        return 0;
    }

    /// <summary>Whether process <paramref name="pid"/> has (or had, in TIME_WAIT terms: any state) a TCP connection to 127.0.0.1:<paramref name="port"/>.</summary>
    public static bool Reached(int pid, int port) =>
        Tcp().Any(row => row.Pid == pid && row.Remote.Port == port && IPAddress.IsLoopback(row.Remote.Address));
}
