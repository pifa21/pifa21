using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace Pifa21.SelfHost.Launcher;

/// <summary>
/// Installs the server's client pack into runtime-&lt;version&gt; and its public trust anchors into
/// runtime-&lt;version&gt;\trust-anchors, checking every size and SHA-256 the manifests name. A zip entry that would land
/// outside the folder, or a trust anchor holding a private key, fails the install. A finished install carries a marker
/// with the zip's hash, so an interrupted one is never mistaken for a good one.
/// </summary>
public static class PackInstaller
{
    private const string Marker = ".pifa21-installed";

    public static async Task<string> EnsurePackAsync(ServerApi api, InstallManifest manifest, string root, Action<string> info, CancellationToken cancel)
    {
        var target = Path.Combine(root, "runtime-" + manifest.Version);
        var marker = Path.Combine(target, Marker);
        if (File.Exists(marker) && File.ReadAllText(marker).Trim() == manifest.Runtime.Sha256) return target;

        Directory.CreateDirectory(root);
        info($"Installing client pack {manifest.Version}");
        var zipPath = Path.Combine(root, manifest.Runtime.Name + ".download");
        try
        {
            await using (var source = await api.OpenInstallFileAsync(manifest.Runtime.Name, cancel))
            await using (var file = File.Create(zipPath))
            {
                await CopyLimitedAsync(source, file, manifest.Runtime.Size, cancel);
            }
            await VerifyFileAsync(zipPath, manifest.Runtime, cancel);
            var staging = target + ".partial";
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
            ExtractSafely(zipPath, staging);
            if (!File.Exists(Path.Combine(staging, "runtime.json"))) throw new ContractException("The client pack has no runtime.json at its root.");
            if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
            Directory.Move(staging, target);
            File.WriteAllText(marker, manifest.Runtime.Sha256);
        }
        finally
        {
            if (File.Exists(zipPath)) File.Delete(zipPath);
        }
        foreach (var old in Directory.EnumerateDirectories(root, "runtime-*").Where(dir => !string.Equals(dir, target, StringComparison.OrdinalIgnoreCase)))
        {
            try { Directory.Delete(old, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        return target;
    }

    public static async Task<string> SyncTrustAnchorsAsync(ServerApi api, string installDir, CancellationToken cancel)
    {
        var files = await api.TrustManifestAsync(cancel);
        var folder = Path.Combine(installDir, "trust-anchors");
        Directory.CreateDirectory(folder);
        foreach (var file in files)
        {
            var bytes = await api.TrustAnchorAsync(file.Name, cancel);
            if (bytes.LongLength != file.Size || Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant() != file.Sha256)
                throw new ContractException($"Trust anchor {file.Name} does not match its manifest.");
            if (Encoding.ASCII.GetString(bytes).Contains("PRIVATE KEY", StringComparison.Ordinal))
                throw new ContractException($"Trust anchor {file.Name} holds a private key; refusing it.");
            await File.WriteAllBytesAsync(Path.Combine(folder, file.Name), bytes, cancel);
        }
        foreach (var stale in Directory.EnumerateFiles(folder).Where(path => !files.Any(file => file.Name == Path.GetFileName(path))))
            File.Delete(stale);
        return folder;
    }

    /// <summary>Extracts a zip, refusing any entry whose path resolves outside <paramref name="destination"/>.</summary>
    public static void ExtractSafely(string zipPath, string destination)
    {
        Directory.CreateDirectory(destination);
        using var archive = ZipFile.OpenRead(zipPath);
        foreach (var entry in archive.Entries)
        {
            var path = Path.GetFullPath(Path.Combine(destination, entry.FullName.Replace('\\', '/')));
            if (!RuntimePlanReader.Inside(destination, path)) throw new ContractException($"The client pack entry {entry.FullName} escapes its folder.");
            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
            {
                Directory.CreateDirectory(path);
                continue;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            entry.ExtractToFile(path, overwrite: false);
        }
    }

    private static async Task CopyLimitedAsync(Stream source, Stream target, long expected, CancellationToken cancel)
    {
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, cancel)) > 0)
        {
            total += read;
            if (total > expected) throw new ContractException("The client pack is larger than its manifest says.");
            await target.WriteAsync(buffer.AsMemory(0, read), cancel);
        }
    }

    private static async Task VerifyFileAsync(string path, ManifestFile expected, CancellationToken cancel)
    {
        await using var stream = File.OpenRead(path);
        if (stream.Length != expected.Size) throw new ContractException("The client pack size does not match its manifest.");
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancel)).ToLowerInvariant();
        if (hash != expected.Sha256) throw new ContractException("The client pack SHA-256 does not match its manifest.");
    }
}
