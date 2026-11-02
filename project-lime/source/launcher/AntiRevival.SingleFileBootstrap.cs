using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AntiRevival.Launcher;

/// <summary>
/// Prepares the runtime this launcher exe runs: the newest installed in place (<see cref="SelfUpdate"/>), or the runtime bundled in this exe, extracted once into
/// components\&lt;payload SHA-256&gt; and verified file by file.
/// </summary>
internal static class SingleFileBootstrap
{
    private const string PayloadResourceName = "AntiRevival.LauncherPayload.zip";

    /// <summary>The version of the runtime bundled in this exe (null for a build without a payload).</summary>
    public static Version? BundledVersion()
    {
        using Stream? payload = typeof(SingleFileBootstrap).Assembly.GetManifestResourceStream(PayloadResourceName);
        if (payload is null) return null;
        using ZipArchive archive = new(payload, ZipArchiveMode.Read);
        ZipArchiveEntry? entry = archive.GetEntry(RuntimeStore.VersionName);
        if (entry is null) return null;
        using StreamReader reader = new(entry.Open());
        return RuntimeStore.ParseVersion(reader.ReadToEnd())?.Version;
    }

    /// <summary>
    /// The runtime to run: the newest one installed in place by <see cref="SelfUpdate"/> (active.json; owner, 2026-11-02:
    /// the launcher updates itself, it is never reinstalled) when it is newer than the one bundled in this exe and this exe
    /// can start it; otherwise the bundled runtime. Every file of an installed runtime was hashed when it was installed;
    /// a start checks that each one is still there at its size.
    /// </summary>
    public static async Task<string> PrepareAsync(IProgress<string> progress, CancellationToken cancellationToken)
    {
        Version? bundled = BundledVersion();
        if (RuntimeStore.ReadActive() is { } active && RuntimeStore.ReadVersion(active) is { } installed &&
            installed.StubApi <= RuntimeStore.StubApi && (bundled is null || installed.Version > bundled))
        {
            progress.Report("Starting…");
            if (await RuntimeStore.VerifyAsync(active, null, cancellationToken, hashFiles: false)) return active;
            Log($"Installed update {installed.Version} in {active} is incomplete; using the bundled runtime.");
        }
        return await PrepareBundledAsync(progress, cancellationToken);
    }

    public static void Log(string message)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.BootstrapLogs);
            File.AppendAllText(Path.Combine(AppPaths.BootstrapLogs, "bootstrap.log"), $"[{DateTimeOffset.Now:O}] {message}\r\n");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static async Task<string> PrepareBundledAsync(IProgress<string> progress, CancellationToken cancellationToken)
    {
        await using Stream payload = typeof(SingleFileBootstrap).Assembly.GetManifestResourceStream(PayloadResourceName)
            ?? throw new InvalidOperationException("This launcher was built without its runtime payload. Download a complete launcher build.");
        // The runtime folder is named after the manifest's hash (it lists every file's SHA-256), so a new build gets a new
        // folder without hashing the whole 200 MB payload at every start.
        string payloadHash;
        using (ZipArchive peek = new(payload, ZipArchiveMode.Read, leaveOpen: true))
        await using (Stream manifestStream = (peek.GetEntry(RuntimeStore.ManifestName)
                         ?? throw new InvalidDataException("The embedded runtime manifest is missing.")).Open())
            payloadHash = Convert.ToHexString(await SHA256.HashDataAsync(manifestStream, cancellationToken));
        payload.Position = 0;

        string components = RuntimeStore.ComponentsRoot;
        string destination = Path.Combine(components, payloadHash);
        Directory.CreateDirectory(components);

        // Every file was hashed when it was unpacked; later starts only check that each one is still there, full size.
        progress.Report("Starting…");
        if (await RuntimeStore.VerifyAsync(destination, payloadHash, cancellationToken, hashFiles: false))
        {
            return destination;
        }

        string staging = Path.Combine(components, ".staging-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            progress.Report("Setting up Anti Revival (first start of this version)…|0");
            using ZipArchive archive = new(payload, ZipArchiveMode.Read, leaveOpen: true);
            ZipArchiveEntry manifestEntry = archive.GetEntry(RuntimeStore.ManifestName)
                ?? throw new InvalidDataException("The embedded runtime manifest is missing.");
            List<PayloadEntry> manifest;
            using (StreamReader reader = new(manifestEntry.Open()))
                manifest = RuntimeStore.ParseManifest(await reader.ReadToEndAsync(cancellationToken));
            await using (Stream manifestSource = manifestEntry.Open())
            await using (FileStream manifestTarget = File.Create(Path.Combine(staging, RuntimeStore.ManifestName)))
                await manifestSource.CopyToAsync(manifestTarget, cancellationToken);

            Dictionary<string, ZipArchiveEntry> entries = archive.Entries
                .Where(entry => !string.Equals(entry.FullName, RuntimeStore.ManifestName, StringComparison.Ordinal))
                .ToDictionary(entry => RuntimeStore.NormalizeRelativePath(entry.FullName), StringComparer.OrdinalIgnoreCase);
            if (manifest.Count != entries.Count)
                throw new InvalidDataException("The embedded runtime manifest does not match the payload.");

            long totalBytes = manifest.Sum(entry => entry.Length);
            long completedBytes = 0;
            foreach (PayloadEntry item in manifest)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string relative = RuntimeStore.NormalizeRelativePath(item.Path);
                if (!entries.TryGetValue(relative, out ZipArchiveEntry? zipped) || zipped.Length != item.Length)
                    throw new InvalidDataException($"A bundled component is missing or has an invalid size: {relative}");
                string output = RuntimeStore.FileIn(staging, item.Path);
                Directory.CreateDirectory(Path.GetDirectoryName(output)!);
                await using Stream source = zipped.Open();
                await using FileStream target = new(output, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, useAsync: true);
                using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                byte[] buffer = new byte[131072];
                int read;
                while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    hash.AppendData(buffer, 0, read);
                }
                await target.FlushAsync(cancellationToken);
                string actualHash = Convert.ToHexString(hash.GetHashAndReset());
                if (!string.Equals(actualHash, item.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"A bundled component failed its integrity check: {relative}");
                completedBytes += item.Length;
                progress.Report($"Setting up Anti Revival (first start of this version)…|{100 * completedBytes / Math.Max(1, totalBytes)}");
            }

            await File.WriteAllTextAsync(Path.Combine(staging, RuntimeStore.CompleteName), payloadHash, cancellationToken);
            if (Directory.Exists(destination))
            {
                string quarantine = Path.Combine(components, ".invalid-" + Guid.NewGuid().ToString("N"));
                Directory.Move(destination, quarantine);
            }
            Directory.Move(staging, destination);
            return destination;
        }
        catch
        {
            if (Directory.Exists(staging))
            {
                string quarantine = Path.Combine(components, ".incomplete-" + Guid.NewGuid().ToString("N"));
                Directory.Move(staging, quarantine);
            }
            throw;
        }
    }
}
/// <summary>The start screen: logo, what is happening and, while a new version unpacks, how far it is.</summary>
internal sealed class BootstrapWindow : Window
{
    private readonly TextBlock status;
    private readonly ProgressBar progress;

    public BootstrapWindow()
    {
        Title = "Anti Revival";
        Width = 460;
        Height = 290;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = true;
        MouseLeftButtonDown += (_, _) => DragMove();
        var accent = new SolidColorBrush(Color.FromRgb(0x9B, 0x5C, 0xE0));
        var panel = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(36, 0, 36, 0) };
        try
        {
            panel.Children.Add(new Image
            {
                Source = new System.Windows.Media.Imaging.BitmapImage(new Uri("pack://application:,,,/assets/AntiRevivalLogo.png")),
                Width = 72, Height = 72, Margin = new Thickness(0, 0, 0, 14),
            });
        }
        catch (Exception error) when (error is IOException or UriFormatException or NotSupportedException) { }
        panel.Children.Add(new TextBlock { Text = "ANTI REVIVAL", FontSize = 22, FontWeight = FontWeights.Black, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center });
        panel.Children.Add(new TextBlock { Text = "FIFA 21 · FIFA 20 Ultimate Team", FontSize = 12, Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0x9A, 0xA2)), HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 4, 0, 22) });
        progress = new ProgressBar { IsIndeterminate = true, Height = 4, Foreground = accent, Background = new SolidColorBrush(Color.FromRgb(0x24, 0x24, 0x2B)), BorderThickness = new Thickness(0) };
        panel.Children.Add(progress);
        status = new TextBlock { Text = "Starting…", FontSize = 12, Foreground = new SolidColorBrush(Color.FromRgb(0xB5, 0xB5, 0xBA)), HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 10, 0, 0) };
        panel.Children.Add(status);
        Content = new Border
        {
            CornerRadius = new CornerRadius(16), BorderThickness = new Thickness(1), BorderBrush = new SolidColorBrush(Color.FromRgb(0x2A, 0x1A, 0x40)),
            Background = new LinearGradientBrush(Color.FromRgb(0x17, 0x13, 0x1F), Color.FromRgb(0x0B, 0x0B, 0x0E), 90),
            Child = panel,
        };
    }

    /// <summary>"text" or "text|percent".</summary>
    public void Report(string message) => Dispatcher.Invoke(() =>
    {
        string[] parts = message.Split('|');
        status.Text = parts.Length > 1 && int.TryParse(parts[1], out int percent) ? $"{parts[0]} {percent}%" : parts[0];
        progress.IsIndeterminate = parts.Length < 2;
        if (parts.Length > 1 && int.TryParse(parts[1], out int value)) progress.Value = value;
    });
}
