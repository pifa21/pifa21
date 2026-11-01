using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using AntiRevival.Launcher;

namespace AntiRevival.Updater;

/// <summary>
/// The Anti Revival updater exe. Opening it starts the update at once; on a problem it shows what to do and a Retry
/// button. <c>--auto</c> runs without a window and exits with 0 (updated or already current), 2 (blocked: the player
/// must act, e.g. close the launcher) or 1 (failed).
/// </summary>
public sealed class UpdaterApp : Application
{
    [STAThread]
    public static int Main(string[] args)
    {
        using Mutex single = new(true, @"Local\AntiRevival.Updater", out bool first);
        bool auto = args.Any(argument => string.Equals(argument, "--auto", StringComparison.OrdinalIgnoreCase));
        // Started by the launcher's Install Update: wait (up to a minute) for that launcher to close before checking.
        int waitAt = Array.FindIndex(args, argument => string.Equals(argument, "--wait-pid", StringComparison.OrdinalIgnoreCase));
        if (waitAt >= 0 && waitAt + 1 < args.Length && int.TryParse(args[waitAt + 1], out int launcherPid))
        {
            try { using Process launcher = Process.GetProcessById(launcherPid); launcher.WaitForExit(60_000); }
            catch (ArgumentException) { }   // already closed
        }
        if (!first)
        {
            if (!auto) MessageBox.Show("The Anti Revival updater is already running.", "Anti Revival Updater", MessageBoxButton.OK, MessageBoxImage.Information);
            return 2;
        }
        if (auto)
        {
            UpdateEngine engine = new(OpenPackage, new SyncProgress<string>(_ => { }), new SyncProgress<double>(_ => { }));
            UpdateResult result = engine.RunAsync(CancellationToken.None).GetAwaiter().GetResult();
            return result.Outcome switch { UpdateOutcome.Updated or UpdateOutcome.AlreadyCurrent => 0, UpdateOutcome.Blocked => 2, _ => 1 };
        }
        UpdaterApp app = new();
        // Anything unexpected is logged and shown instead of closing silently.
        AppDomain.CurrentDomain.UnhandledException += (_, e) => UpdateEngine.Log($"Unhandled error: {e.ExceptionObject}");
        app.DispatcherUnhandledException += (_, e) =>
        {
            UpdateEngine.Log($"Unhandled UI error: {e.Exception}");
            MessageBox.Show($"The updater hit an unexpected error: {e.Exception.Message}\n\nLog: {UpdateEngine.LogPath}", "Anti Revival Updater", MessageBoxButton.OK, MessageBoxImage.Error);
            e.Handled = true;
        };
        int code = app.Run(new UpdaterWindow());
        UpdateEngine.Log($"Updater window closed (exit {code}).");
        return code;
    }

    internal static Stream? OpenPackage() => typeof(UpdaterApp).Assembly.GetManifestResourceStream(UpdateEngine.PackageResourceName);

    private sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}

internal sealed class UpdaterWindow : Window
{
    private static readonly Brush Accent = new SolidColorBrush(Color.FromRgb(167, 139, 250));
    private static readonly Brush Muted = new SolidColorBrush(Color.FromRgb(160, 160, 170));
    private static readonly Brush Good = new SolidColorBrush(Color.FromRgb(74, 222, 128));
    private static readonly Brush Bad = new SolidColorBrush(Color.FromRgb(248, 113, 113));
    private static readonly Brush Amber = new SolidColorBrush(Color.FromRgb(251, 191, 36));

    private readonly TextBlock heading = new() { FontSize = 18, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 6, 0, 0) };
    private readonly TextBlock versions = new() { FontSize = 12.5, Foreground = Muted, Margin = new Thickness(0, 4, 0, 0) };
    private readonly ProgressBar bar = new() { Height = 8, Minimum = 0, Maximum = 1, Margin = new Thickness(0, 16, 0, 0) };
    private readonly TextBox message = new()
    {
        IsReadOnly = true, TextWrapping = TextWrapping.Wrap, BorderThickness = new Thickness(0), Background = Brushes.Transparent,
        Foreground = Brushes.White, FontSize = 13, Margin = new Thickness(0, 14, 0, 0), VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
    };
    private readonly Button retry = MakeButton("Retry");
    private readonly Button start = MakeButton("Start launcher");
    private readonly Button close = MakeButton("Close");
    private bool working;

    public UpdaterWindow()
    {
        Title = "Anti Revival Updater";
        Width = 560;
        Height = 360;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        ResizeMode = ResizeMode.CanMinimize;
        Background = new SolidColorBrush(Color.FromRgb(17, 17, 20));
        Foreground = Brushes.White;
        bar.Foreground = Accent;
        bar.Background = new SolidColorBrush(Color.FromRgb(49, 49, 54));

        DockPanel root = new() { Margin = new Thickness(24) };
        StackPanel buttons = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        buttons.Children.Add(retry);
        buttons.Children.Add(start);
        buttons.Children.Add(close);
        DockPanel.SetDock(buttons, Dock.Bottom);
        root.Children.Add(buttons);
        StackPanel top = new();
        top.Children.Add(new TextBlock { Text = "ANTI REVIVAL  /  UPDATER", FontSize = 12, FontWeight = FontWeights.Bold, Foreground = Accent });
        top.Children.Add(heading);
        top.Children.Add(versions);
        top.Children.Add(bar);
        DockPanel.SetDock(top, Dock.Top);
        root.Children.Add(top);
        root.Children.Add(message);
        Content = root;

        retry.Visibility = Visibility.Collapsed;
        start.Visibility = Visibility.Collapsed;
        retry.Click += async (_, _) => await RunAsync();
        start.Click += (_, _) => StartLauncher();
        close.Click += (_, _) => Close();
        Closing += (_, args) =>
        {
            UpdateEngine.Log($"Updater window closing (update running: {working}).");
            if (working && MessageBox.Show(this, "The update is still running. Stop it? Your installed launcher stays as it was.",
                    "Anti Revival Updater", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                args.Cancel = true;
        };
        Loaded += async (_, _) => await RunAsync();
    }

    private static Button MakeButton(string text) => new()
    {
        Content = text, MinWidth = 110, Height = 32, Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(14, 0, 14, 0),
        Background = new SolidColorBrush(Color.FromRgb(39, 39, 45)), Foreground = Brushes.White, BorderBrush = new SolidColorBrush(Color.FromRgb(70, 70, 80)),
    };

    private async Task RunAsync()
    {
        working = true;
        retry.Visibility = Visibility.Collapsed;
        start.Visibility = Visibility.Collapsed;
        close.IsEnabled = true;
        bar.IsIndeterminate = false;
        bar.Value = 0;
        bar.Foreground = Accent;
        message.Foreground = Brushes.White;
        UpdateEngine engine = new(UpdaterApp.OpenPackage, new Progress<string>(text => message.Text = text), new Progress<double>(value => bar.Value = value));
        Version? target = engine.ReadPackageVersion();
        heading.Text = target is null ? "Anti Revival update" : $"Updating to version {target}";
        versions.Text = "Checking the installed version…";
        UpdateResult result = await Task.Run(() => engine.RunAsync(CancellationToken.None));
        working = false;
        versions.Text = $"Installed: {engine.InstalledVersion?.ToString() ?? "not found"}    Update: {engine.PackageVersion?.ToString() ?? target?.ToString() ?? "?"}";
        message.Text = result.Message + (result.Outcome is UpdateOutcome.Failed or UpdateOutcome.Blocked ? $"\n\nLog: {UpdateEngine.LogPath}" : "");
        switch (result.Outcome)
        {
            case UpdateOutcome.Updated:
                heading.Text = $"Updated to version {engine.PackageVersion}";
                bar.Value = 1;
                bar.Foreground = Good;
                versions.Text = $"Installed: {engine.PackageVersion}";
                break;
            case UpdateOutcome.AlreadyCurrent:
                heading.Text = "Already up to date";
                bar.Value = 1;
                bar.Foreground = Good;
                break;
            case UpdateOutcome.Blocked:
                heading.Text = "Action needed";
                bar.Foreground = Amber;
                retry.Visibility = Visibility.Visible;
                break;
            default:
                heading.Text = "The update did not finish";
                bar.Foreground = Bad;
                message.Foreground = new SolidColorBrush(Color.FromRgb(255, 200, 200));
                retry.Visibility = Visibility.Visible;
                break;
        }
        if (result.Outcome is UpdateOutcome.Updated or UpdateOutcome.AlreadyCurrent && LauncherPath() is not null)
            start.Visibility = Visibility.Visible;
    }

    private static string? LauncherPath()
    {
        string? path = RuntimeStore.ReadLauncherLocation().Path;
        return path is not null && File.Exists(path) ? path : null;
    }

    private void StartLauncher()
    {
        if (LauncherPath() is not { } path) return;
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(path)! });
            Close();
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or IOException)
        {
            message.Text = $"Could not start the launcher ({error.Message}). Open it yourself from {path}.";
        }
    }
}
