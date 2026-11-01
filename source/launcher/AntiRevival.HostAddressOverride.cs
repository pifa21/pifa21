using System.Net;
using System.Net.Sockets;

namespace AntiRevival.Launcher;

/// <summary>Validation and ordering for a player-supplied host address alongside a signed invite code.</summary>
internal static class HostAddressOverride
{
    public static string? Normalize(string? text)
    {
        text = (text ?? "").Trim();
        if (text.Length == 0) return null;
        if (!IPAddress.TryParse(text, out IPAddress? address) || address.AddressFamily != AddressFamily.InterNetwork || text.Count(c => c == '.') != 3)
            throw new FormatException("Enter the host's IPv4 address, for example 149.106.245.194.");

        byte[] bytes = address.GetAddressBytes();
        if (IPAddress.IsLoopback(address) || bytes[0] == 0 || bytes[0] >= 224 || (bytes[0] == 169 && bytes[1] == 254))
            throw new FormatException("Enter the host's LAN, ZeroTier or public IPv4 address; loopback, link-local and multicast addresses cannot be used.");
        return address.ToString();
    }

    /// <summary>Moves an explicitly supplied address ahead of invite addresses without losing the fallbacks.</summary>
    public static List<string> Prioritize(IEnumerable<string> hosts, string? preferredHost)
    {
        List<string> result = hosts.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (preferredHost is null) return result;
        int index = result.FindIndex(host => string.Equals(host, preferredHost, StringComparison.OrdinalIgnoreCase));
        if (index > 0)
        {
            result.RemoveAt(index);
            result.Insert(0, preferredHost);
        }
        else if (index < 0)
            result.Insert(0, preferredHost);
        return result;
    }
}
