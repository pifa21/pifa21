using Microsoft.Win32;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace AntiRevival.Launcher;

/// <summary>
/// The Anti Revival launcher: choose FIFA 21 or FIFA 20 and an account, press Play. Every match and club is on the
/// Anti Revival VPS (the server codes are built in, see <see cref="VpsEdition"/>); this PC never hosts.
/// </summary>
public partial class PlayWindow : Window
{
    private readonly Fifa20OnlineManager fifa20;
    private readonly Fifa21OnlineManager fifa21;
    private readonly DispatcherTimer refreshTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private bool busy;
    private string lastError = "";

    private sealed record StepRow(string Name, string Detail, Brush Brush);

    private Brush Brush(string key) => (Brush)FindResource(key);
    private bool Is21 => Fifa21Radio.IsChecked == true;
    private bool Fifa20Active => fifa20.IsHostRunning || fifa20.IsGuestRunning;
    private bool Fifa21Active => fifa21.IsHostRunning || fifa21.IsGuestConnected;
    private AccountProfiles Accounts => Is21 ? fifa21.Accounts : fifa20.Accounts;

    public PlayWindow(string runtimeRoot)
    {
        InitializeComponent();
        VersionText.Text = RuntimeStore.ReadVersion(runtimeRoot) is { } version ? "v" + version.Version : "";
        fifa20 = new Fifa20OnlineManager(runtimeRoot);
        fifa21 = new Fifa21OnlineManager(runtimeRoot);
        // Portable clubs: when two copies of an account's club differ, the player picks the main one.
        fifa21.ClubConflictResolver = conflict => Dispatcher.InvokeAsync(() => ClubChoiceWindow.Ask(this, conflict)).Task;
        fifa20.ClubConflictResolver = conflict => Dispatcher.InvokeAsync(() => ClubChoiceWindow.Ask(this, conflict)).Task;
        fifa20.StateChanged += () => Dispatcher.BeginInvoke(Render);
        fifa21.StateChanged += () => Dispatcher.BeginInvoke(Render);

        string game = fifa20.LoadSettings()["selectedGame"]?.GetValue<string>() ?? "21";
        (game == "20" ? Fifa20Radio : Fifa21Radio).IsChecked = true;
        RefreshAccounts();

        refreshTimer.Tick += (_, _) => { if (!busy) Render(); };
        refreshTimer.Start();
        Render();
    }

    private void Game_Checked(object sender, RoutedEventArgs e)
    {
        if (fifa20 is null) return;   // during InitializeComponent
        try { fifa20.SaveSettings(s => s["selectedGame"] = Is21 ? "21" : "20"); } catch (IOException) { }
        lastError = "";
        RefreshAccounts();
        Render();
    }

    private void RefreshAccounts()
    {
        AccountComboBox.ItemsSource = Accounts.All();
        AccountComboBox.Text = Accounts.Selected(host: false);
    }

    /// <summary>The typed or chosen account, spelled as saved when it differs only in case (one account per name).</summary>
    private string ChosenAccount()
    {
        string typed = AccountComboBox.Text.Trim();
        return Accounts.All().FirstOrDefault(name => string.Equals(name, typed, StringComparison.OrdinalIgnoreCase)) ?? typed;
    }

    private async void PlayButton_Click(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        string code = VpsEdition.Code(Is21);
        if (code.Length == 0) { Fail("This launcher was built without the server's address. Ask the owner for a new launcher."); return; }
        string account = ChosenAccount();
        if (AccountProfiles.Problem(account) is { } problem) { Fail(problem); AccountComboBox.Focus(); return; }
        if (Is21)
        {
            await RunAsync(() => fifa21.GuestAndPlayAsync(code, Fifa20Active, NetworkMode.Lan, account, null));
        }
        else
        {
            if (Fifa21Active) { Fail("FIFA 21 is running. Press Stop first."); return; }
            JoinTarget target;
            try { target = JoinTarget.Parse(code); }
            catch (FormatException error) { Fail("The built-in server code is damaged: " + error.Message); return; }
            await RunAsync(() => fifa20.GuestAndPlayAsync(target, NetworkMode.Lan, account));
        }
        RefreshAccounts();
    }

    private async void StopButton_Click(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        await RunAsync(async () =>
        {
            var messages = new List<string>();
            if (Fifa20Active || fifa20.HostsRoutingActive) messages.Add(await fifa20.StopPlayAsync());
            if (Fifa21Active || fifa21.HostsRoutingActive) messages.Add(await fifa21.StopPlayAsync());
            string problem = string.Join(" ", messages.Where(m => !m.StartsWith("Stopped", StringComparison.Ordinal)));
            if (problem.Length > 0) throw new InvalidOperationException(problem);
        });
    }

    private async Task RunAsync(Func<Task> work)
    {
        busy = true;
        lastError = "";
        Render();
        try { await work(); }
        catch (Exception error)
        {
            lastError = error.Message;
            (Is21 ? (Action<string>)fifa21.Log : fifa20.Log)("Action failed: " + error.Message);
        }
        finally
        {
            busy = false;
            Render();
        }
    }

    private void Fail(string text)
    {
        lastError = text;
        Render();
    }

    private void Render()
    {
        bool anyActive = Fifa20Active || Fifa21Active;
        IReadOnlyList<ServiceCheck> steps = Is21 ? fifa21.PlaySteps : fifa20.PlaySteps;
        ServiceCheck? failed = steps.LastOrDefault(s => s.Required && !s.Ok);
        ServiceCheck? connection = steps.LastOrDefault(s => s.Name == "Game connection");

        GameTitle.Text = Is21 ? "FIFA 21 Ultimate Team" : "FIFA 20 Ultimate Team";
        StepsList.ItemsSource = steps.Select(step => new StepRow(step.Name, step.Detail,
            step.Ok ? Brush("SuccessBrush") : step.Required ? Brush("DangerBrush") : Brush("WarningBrush"))).ToList();

        string errorText = failed is not null ? $"{failed.Name}: {failed.Detail}" : lastError;
        ErrorText.Text = busy ? "" : errorText;
        ErrorText.Visibility = ErrorText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        (StatusText.Text, StatusDot.Fill) =
            busy ? ("Working… each step appears below.", Brush("WarningBrush"))
            : errorText.Length > 0 ? ("Play did not start.", Brush("DangerBrush"))
            : connection is { Ok: true } ? ("Playing on the Anti Revival server.", Brush("SuccessBrush"))
            : anyActive ? ("Connected. The game is starting.", Brush("SuccessBrush"))
            : ("Choose your account and press Play.", Brush("MutedBrush"));

        string gamePath = Is21 ? fifa21.GamePath : fifa20.GamePath;
        bool found = File.Exists(gamePath);
        GameMissingRow.Visibility = found ? Visibility.Collapsed : Visibility.Visible;
        GameMissingText.Text = $"{(Is21 ? "FIFA21.exe" : "FIFA20.exe")} was not found on this PC.";

        AccountComboBox.IsEnabled = Fifa20Radio.IsEnabled = Fifa21Radio.IsEnabled = !busy && !anyActive;
        PlayButton.IsEnabled = !busy && !anyActive && found;
        PlayButton.Content = busy ? "WORKING…" : "PLAY";
        StopButton.Visibility = anyActive || fifa20.HostsRoutingActive || fifa21.HostsRoutingActive ? Visibility.Visible : Visibility.Collapsed;
        StopButton.IsEnabled = !busy;
    }

    private void BrowseGameButton_Click(object sender, RoutedEventArgs e)
    {
        string exe = Is21 ? "FIFA21.exe" : "FIFA20.exe";
        var dialog = new OpenFileDialog { Title = $"Select {exe}", Filter = $"{exe}|{exe}", CheckFileExists = true };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            if (Is21) fifa21.SaveGamePath(dialog.FileName); else fifa20.SaveGamePath(dialog.FileName);
            lastError = "";
        }
        catch (Exception error) when (error is InvalidOperationException or IOException) { lastError = error.Message; }
        Render();
    }

    private void OpenLogsButton_Click(object sender, RoutedEventArgs e)
    {
        string folder = Is21 ? fifa21.LogsRoot : fifa20.LogsRoot;
        Directory.CreateDirectory(folder);
        Process.Start(new ProcessStartInfo { FileName = folder, UseShellExecute = true });
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if ((Fifa20Active || Fifa21Active) &&
            MessageBox.Show(this, "A game session is running. Closing stops it and restores the hosts file.\n\nClose anyway?",
                "Anti Revival", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
        {
            e.Cancel = true;
            return;
        }
        refreshTimer.Stop();
        foreach (HostsRouting routing in new[] { HostsRouting.Fifa20, HostsRouting.Fifa21 })
        {
            if (AppPaths.IsSandbox || !routing.HasOurLines()) continue;   // a test launcher leaves the PC's hosts file alone
            string? problem = Task.Run(routing.RemoveAsync).GetAwaiter().GetResult();
            if (problem is not null) MessageBox.Show(this, problem, "Anti Revival — hosts file", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        fifa20.Dispose();
        fifa21.Dispose();
        InstanceRegistry.Current.ReleaseAll();
    }

    private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        for (DependencyObject? source = e.OriginalSource as DependencyObject; source is not null && !ReferenceEquals(source, this);
             source = source is Visual ? VisualTreeHelper.GetParent(source) : LogicalTreeHelper.GetParent(source))
            if (source is ButtonBase or System.Windows.Controls.ComboBox or System.Windows.Controls.TextBox or System.Windows.Documents.Hyperlink) return;
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    private void MinimizeButton_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
}
