using System.Net;

namespace AntiRevival.Launcher;

/// <summary>One service/protocol check as reported by anti_revival_fifa20.py.</summary>
internal sealed record ServiceCheck(string Name, bool Required, bool Ok, string Detail);

/// <summary>Which network a session uses: the physical LAN (plus router/relay paths) or a ZeroTier virtual network.</summary>
internal enum NetworkMode { Lan, ZeroTier }

/// <summary>An IPv4 address of this PC on the selected network (LAN: physical adapters; ZeroTier: ZeroTier adapters).</summary>
internal sealed record HostAddressOption(string Address, int PrefixLength, string InterfaceName, NetworkMode Mode = NetworkMode.Lan)
{
    /// <summary>The adapter has an IPv4 default gateway (it is the one plugged into the home router).</summary>
    public bool RouterAttached { get; init; }

    public string RemoteSubnet
    {
        get
        {
            byte[] bytes = IPAddress.Parse(Address).GetAddressBytes();
            uint value = (uint)(bytes[0] << 24 | bytes[1] << 16 | bytes[2] << 8 | bytes[3]);
            uint mask = PrefixLength <= 0 ? 0 : uint.MaxValue << (32 - Math.Min(32, PrefixLength));
            uint network = value & mask;
            return $"{network >> 24}.{(network >> 16) & 255}.{(network >> 8) & 255}.{network & 255}/{PrefixLength}";
        }
    }

    public override string ToString() => $"{Address}  ·  {(Mode == NetworkMode.ZeroTier ? "ZeroTier" : "LAN")} ({InterfaceName})";

    /// <summary>True when <paramref name="address"/> is in this address's subnet.</summary>
    public bool Contains(string address) => new HostAddressOption(address, PrefixLength, "").RemoteSubnet == RemoteSubnet;
}
