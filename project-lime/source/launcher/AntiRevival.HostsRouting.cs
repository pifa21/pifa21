using System.IO;
using System.Text.RegularExpressions;

namespace AntiRevival.Launcher;

/// <summary>
/// FIFA 20 hosts routing, the same eight entries as the upstream Online Client
/// (Odyssey HostsFile.RedirectLines / Launch-LocalFUT.ps1 FIX17): FIFA 20 connects to these EA
/// names, and the Online Client listens for them on 127.0.0.1. Each line carries a marker so
/// removal deletes exactly what was added; unrelated entries are never edited. If another
/// entry already sends one of these names elsewhere, nothing is changed and that is reported.
/// The hosts file is protected, so add/remove each need one Windows (UAC) approval.
/// </summary>
internal sealed class HostsRouting
{
    /// <summary>FIFA 20: the upstream Online Client's eight names (redirector + FUT).</summary>
    public static readonly HostsRouting Fifa20 = new("# anti-revival-fifa20", InstanceRegistry.HostsFifa20,
    [
        "spring18.gosredirector.ea.com", "utas.external.s2.fut.ea.com", "utas.external.s3.fut.ea.com",
        "utas.external.fut.ea.com", "utas.s2.fut.ea.com", "utas.s3.fut.ea.com", "utas.fut.ea.com", "fut.ea.com",
    ]);

    /// <summary>FIFA 21: the four redirector names the Aurora 21 launcher routes (Local-Routing.ps1); FUT URLs come from the server.</summary>
    public static readonly HostsRouting Fifa21 = new("# anti-revival-fifa21", InstanceRegistry.HostsFifa21,
    [
        "spring18.gosredirector.ea.com", "spring18.gosredirector.stest.ea.com",
        "spring18.gosredirector.scert.ea.com", "spring18.gosredirector.sdev.ea.com",
    ]);

    public string Marker { get; }
    public string[] Names { get; }
    /// <summary>The instance-registry resource for these entries (several launchers on one PC share one hosts file).</summary>
    public string Resource { get; }
    /// <summary>Why the last <see cref="RemoveAsync"/> left the entries in place, or null.</summary>
    public string? LastKeptReason { get; private set; }

    private HostsRouting(string marker, string resource, string[] names) { Marker = marker; Resource = resource; Names = names; }

    /// <summary>Records that this launcher's game relies on the entries, so another launcher's Stop or exit keeps them.</summary>
    public void Use() => InstanceRegistry.Current.Claim(Resource);

    public static string HostsPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "drivers", "etc", "hosts");

    private static IEnumerable<string[]> ActiveEntries() =>
        File.ReadAllLines(HostsPath).Select(line => line.Split('#')[0].Trim()).Where(text => text.Length > 0)
            .Select(text => text.Split((char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries)).Where(parts => parts.Length >= 2);

    /// <summary>True when every name resolves to 127.0.0.1 through the hosts file.</summary>
    public bool IsInstalled()
    {
        try
        {
            var map = ActiveEntries().SelectMany(parts => parts.Skip(1).Select(name => (name, address: parts[0])))
                .GroupBy(item => item.name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().address, StringComparer.OrdinalIgnoreCase);
            return Names.All(name => map.TryGetValue(name, out string? address) && address == "127.0.0.1");
        }
        catch (IOException) { return false; }
    }

    public bool HasOurLines()
    {
        try { return File.ReadAllLines(HostsPath).Any(line => line.TrimEnd().EndsWith(Marker, StringComparison.Ordinal)); }
        catch (IOException) { return false; }
    }

    /// <summary>Entries not made by Anti Revival that send one of the names to another address.</summary>
    public List<string> Conflicts()
    {
        try
        {
            return File.ReadAllLines(HostsPath)
                .Where(line => !line.TrimEnd().EndsWith(Marker, StringComparison.Ordinal))
                .Where(line =>
                {
                    string text = line.Split('#')[0].Trim();
                    string[] parts = text.Split((char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                    return parts.Length >= 2 && parts[0] != "127.0.0.1" && parts.Skip(1).Any(name => Names.Contains(name, StringComparer.OrdinalIgnoreCase));
                })
                .Select(line => line.Trim()).ToList();
        }
        catch (IOException) { return []; }
    }

    /// <summary>Adds the missing entries (one UAC prompt). Returns null on success, otherwise the reason.</summary>
    public async Task<string?> InstallAsync()
    {
        if (IsInstalled()) return null;
        List<string> conflicts = Conflicts();
        if (conflicts.Count > 0)
            return "The hosts file already sends FIFA to another server, so Anti Revival did not change it:\n  " +
                   string.Join("\n  ", conflicts) + "\nRemove or comment out those lines (or close the other FIFA launcher), then try again.";
        string script = "$ErrorActionPreference='Stop'; $p = Join-Path $env:WINDIR 'System32\\drivers\\etc\\hosts'; " +
                        "$lines = [System.Collections.Generic.List[string]]([IO.File]::ReadAllLines($p)); $added = 0; " +
                        $"foreach ($n in @({string.Join(",", Names.Select(n => $"'{n}'"))})) {{ " +
                        "  $exists = $lines | Where-Object { ($_ -split '#')[0] -match ('^\\s*127\\.0\\.0\\.1\\s+(.*\\s)?' + [regex]::Escape($n) + '(\\s|$)') }; " +
                        $"  if (-not $exists) {{ $lines.Add('127.0.0.1 ' + $n + ' {Marker}'); $added++ }} }}; " +
                        "if ($added -gt 0) { [IO.File]::WriteAllText($p, (($lines -join \"`r`n\") + \"`r`n\"), [Text.Encoding]::ASCII) }; " +
                        "ipconfig /flushdns | Out-Null; exit 0";
        int code = await PowerShell.RunElevatedAsync(script);
        if (code == 1223) return "Windows administrator approval was declined, so the hosts routing was not added and the game was not started.";
        if (code != 0) return $"Windows could not update the hosts file (exit {code}). Antivirus software may protect it.";
        return IsInstalled() ? null : "The hosts entries were written but are not effective (antivirus or another tool may have reverted them).";
    }

    /// <summary>Removes only Anti Revival's marked lines (one UAC prompt). Returns null on success.</summary>
    public async Task<string?> RemoveAsync()
    {
        InstanceRegistry.Current.Release(Resource);
        LastKeptReason = null;
        if (InstanceRegistry.Current.OtherHolder(Resource) is { } other)
        {
            // Another launcher on this PC (a host or a same-PC guest) still has a game that needs these entries.
            LastKeptReason = $"The hosts entries were kept: another Anti Revival launcher on this PC (launcher {other.Split('-')[0]}) is still using them.";
            return null;
        }
        if (!HasOurLines()) return null;
        string script = "$ErrorActionPreference='Stop'; $p = Join-Path $env:WINDIR 'System32\\drivers\\etc\\hosts'; " +
                        $"$kept = [IO.File]::ReadAllLines($p) | Where-Object {{ -not $_.TrimEnd().EndsWith('{Marker}') }}; " +
                        "[IO.File]::WriteAllText($p, (($kept -join \"`r`n\") + \"`r`n\"), [Text.Encoding]::ASCII); ipconfig /flushdns | Out-Null; exit 0";
        int code = await PowerShell.RunElevatedAsync(script);
        if (code == 1223) return "Windows administrator approval was declined; the Anti Revival hosts entries are still present. Use Stop again to remove them.";
        return code == 0 && !HasOurLines() ? null : $"Windows could not restore the hosts file (exit {code}).";
    }
}
