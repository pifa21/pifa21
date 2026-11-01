using System.Reflection;

namespace AntiRevival.Launcher;

/// <summary>
/// The VPS edition (owner, 2026-11-01: "Play only, not Join or Host"; no player-to-player networking): every match and
/// club lives on the Anti Revival VPS, so the launcher shows one Play button per game and always joins the VPS. Nobody
/// hosts on a home PC. The VPS connection codes (they carry the servers' account
/// tokens) come from the build's environment (VpsFifa21Code, VpsFifa20Code, VpsFifa20QosPort), never from the source.
/// </summary>
internal static class VpsEdition
{
#if VPS_EDITION
    public const bool Enabled = true;   // always set by AntiRevival.Launcher.App.csproj: the one launcher is the VPS launcher
#else
    public const bool Enabled = false;
#endif

    /// <summary>The VPS connection code of a game (AR21:… or AR20:…), empty when this build has none.</summary>
    public static string Code(bool fifa21) => Metadata(fifa21 ? "VpsFifa21Code" : "VpsFifa20Code");

    /// <summary>The UDP QoS port of the VPS's FIFA 20 server (FIFA 21 already uses 17502 on the same machine).</summary>
    public static int Fifa20QosPort => int.TryParse(Metadata("VpsFifa20QosPort"), out int port) && port is > 0 and < 65536 ? port : 17502;

    /// <summary>
    /// The VPS's public port for a FIFA 21 TCP service. Azure only lets in the ports the owner opened (42230, 18443-18446,
    /// 17502), so the VPS forwards 18443-18446 to Blaze, FUT, EASW and SSF (deploy/linux/vps-port-map.sh). The game itself
    /// still talks to the usual ports on 127.0.0.1; only the launcher's forwarder and checks use these.
    /// </summary>
    public static int Fifa21Port(int port) => !Enabled ? port : port switch
    {
        44321 => 18443,
        8090 => 18444,
        42232 => 18445,
        10853 => 18446,
        _ => port,
    };

    private static string Metadata(string key) =>
        typeof(VpsEdition).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == key)?.Value ?? "";
}
