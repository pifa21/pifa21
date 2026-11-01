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
/// Chooses and prepares the runtime this launcher exe runs: the newest verified update installed by the updater
/// (<see cref="RuntimeStore"/>), or else the runtime bundled in this exe, extracted once into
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

    public static async Task<string> PrepareAsync(IProgress<string> progress, CancellationToken cancellationToken)
    {
        Version? bundled = BundledVersion();
        string? active = RuntimeStore.ReadActive();
        if (active is not null && RuntimeStore.ReadVersion(active) is { } installed)
        {
            if (installed.StubApi > RuntimeStore.StubApi)
                Log($"Installed update {installed.Version} needs a newer launcher (API {installed.StubApi}); using the bundled runtime.");
            else if (bundled is not null && installed.Version <= bundled)
                Log($"Bundled runtime {bundled} is not older than installed update {installed.Version}; using the bundled runtime.");
            else
            {
                progress.Report($"Checking installed update {installed.Version}…");
                if (await RuntimeStore.VerifyAsync(active, null, cancellationToken)) return active;
                Log($"Installed update {installed.Version} in {active} failed its integrity check; using the bundled runtime. Run the updater again to repair it.");
            }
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
        string payloadHash = Convert.ToHexString(await SHA256.HashDataAsync(payload, cancellationToken));
        payload.Position = 0;

        string components = RuntimeStore.ComponentsRoot;
        string destination = Path.Combine(components, payloadHash);
        Directory.CreateDirectory(components);

        progress.Report("Checking bundled runtime…");
        if (await RuntimeStore.VerifyAsync(destination, payloadHash, cancellationToken))
        {
            return destination;
        }

        string staging = Path.Combine(components, ".staging-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            progress.Report("Extracting bundled Python, services, and bootstrap…");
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
                progress.Report($"Extracted {Path.GetFileName(relative)} ({completedBytes / 1048576} / {totalBytes / 1048576} MB)…");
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
internal sealed class BootstrapWindow : Window
{
    private readonly TextBlock status;
    private readonly ProgressBar progress;

    public BootstrapWindow()
    {
        Title = "Anti Revival — Preparing";
        Width = 450;
        Height = 165;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        ResizeMode = ResizeMode.NoResize;
        Background = new SolidColorBrush(Color.FromRgb(17, 17, 20));
        Foreground = Brushes.White;
        ShowInTaskbar = true;
        Grid grid = new() { Margin = new Thickness(24) };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(18) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(new TextBlock { Text = "ANTI REVIVAL  /  BOOTSTRAP", FontSize = 13, FontWeight = FontWeights.Bold, Foreground = Brushes.MediumPurple });
        progress = new ProgressBar { IsIndeterminate = true, Height = 8, Foreground = Brushes.MediumPurple, Background = new SolidColorBrush(Color.FromRgb(49, 49, 54)) };
        Grid.SetRow(progress, 1); grid.Children.Add(progress);
        status = new TextBlock { Text = "Initializing…", FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetRow(status, 2); grid.Children.Add(status);
        Content = grid;
    }

    public void Report(string message) => Dispatcher.Invoke(() => status.Text = message);
}
