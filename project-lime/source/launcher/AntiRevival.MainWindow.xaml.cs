using Microsoft.Win32;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace AntiRevival.Launcher;

/// <summary>
/// Online-only launcher: pick FIFA 20 or FIFA 21, then Host &amp; Play or Join &amp; Play. Each game keeps its own
/// manager (services, ports, routing, logs); only one session of one game runs at a time.
/// </summary>
public partial class MainWindow : Window
{
    private readonly Fifa20OnlineManager fifa20;
    private readonly Fifa21OnlineManager fifa21;
    private readonly DispatcherTimer refreshTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private bool busy;
    private string lastError = "";
    private bool loadingTheme;

    private sealed record StepRow(string Name, string Detail, string State, Brush Brush);

    private Brush Success => (Brush)FindResource("SuccessBrush");
    private Brush Warning => (Brush)FindResource("WarningBrush");
    private Brush Danger => (Brush)FindResource("DangerBrush");
    private Brush Muted => (Brush)FindResource("MutedBrush");
    private Brush SuccessSurface => (Brush)FindResource("SuccessSurface");
    private Brush SuccessBorder => (Brush)FindResource("SuccessBorder");
    private Brush WarningSurface => (Brush)FindResource("WarningSurface");
    private Brush WarningBorder => (Brush)FindResource("WarningBorder");

    private bool Is21 => Fifa21Radio.IsChecked == true;
    private bool Fifa20Active => fifa20.IsHostRunning || fifa20.IsGuestRunning;
    private bool Fifa21Active => fifa21.IsHostRunning || fifa21.IsGuestConnected;

    public MainWindow(string runtimeRoot)
    {
        InitializeComponent();
        if (VpsEdition.Enabled)
        {
            // The VPS edition: Play only. Nobody hosts on a home PC and nobody types a code; Play joins the Anti Revival VPS.
            PlayModeChooser.Visibility = Visibility.Collapsed;
            JoinModeRadio.IsChecked = true;
            JoinCodeField.Visibility = Visibility.Collapsed;
            JoinIntroText.Text = "Choose your account and press Play. You play on the Anti Revival server.";
            JoinPlayButton.Content = "PLAY";
        }
        UpdatePlayMode();
        runtimeRootPath = runtimeRoot;
        VersionText.Text = RuntimeStore.ReadVersion(runtimeRoot) is { } version ? "v" + version.Version : "";
        fifa20 = new Fifa20OnlineManager(runtimeRoot);
        fifa21 = new Fifa21OnlineManager(runtimeRoot);
        // Portable clubs: when two copies of an account's club differ, the player picks the main one.
        fifa21.ClubConflictResolver = conflict => Dispatcher.InvokeAsync(() => ClubChoiceWindow.Ask(this, conflict)).Task;
        fifa20.ClubConflictResolver = conflict => Dispatcher.InvokeAsync(() => ClubChoiceWindow.Ask(this, conflict)).Task;
        fifa20.StateChanged += () => Dispatcher.BeginInvoke(Render);
        fifa21.StateChanged += () => Dispatcher.BeginInvoke(Render);

        // The game a player picks is remembered; FIFA 21 the first time.
        string game = fifa20.LoadSettings()["selectedGame"]?.GetValue<string>() ?? "21";
        (game == "21" ? Fifa21Radio : Fifa20Radio).IsChecked = true;
        loadingTheme = true;
        bool useLightTheme = fifa20.LoadSettings()["launcherTheme"]?.GetValue<string>() == "light";
        DarkThemeRadio.IsChecked = !useLightTheme;
        LightThemeRadio.IsChecked = useLightTheme;
        ApplyTheme(useLightTheme);
        loadingTheme = false;
        RefreshAccounts();
        string network = fifa20.LoadSettings()["networkMode"]?.GetValue<string>() ?? "lan";
        (network == "zerotier" ? ZeroTierModeRadio : LanModeRadio).IsChecked = true;
        (string relayAddress, string relayToken) = fifa20.LoadRelaySettings();
        RelayAddressTextBox.Text = relayAddress;
        RelayTokenBox.Password = relayToken;
        RelayStatusText.Text = relayAddress.Length > 0 ? $"Relay {relayAddress} is configured (FIFA 20 only)." : "No relay configured.";
        RefreshGameFiles();
        RefreshSteamSettings();

        // Remove router mappings a crashed session may have left (only ones this launcher recorded).
        _ = fifa20.CleanupAfterCrashAsync();
        _ = fifa21.CleanupAfterCrashAsync();

        refreshTimer.Tick += (_, _) => { RefreshLog(); if (!busy) Render(); };
        refreshTimer.Start();
        SourceInitialized += (_, _) => FitToWorkArea();
        Render();
        RefreshLog();
    }

    // ------------------------------------------------------------------ game selection

    private void PlayMode_Checked(object sender, RoutedEventArgs e) => UpdatePlayMode();

    private void ThemeMode_Checked(object sender, RoutedEventArgs e)
    {
        if (loadingTheme || fifa20 is null || DarkThemeRadio is null || LightThemeRadio is null) return;
        bool useLightTheme = LightThemeRadio.IsChecked == true;
        ApplyTheme(useLightTheme);
        try { fifa20.SaveSettings(settings => settings["launcherTheme"] = useLightTheme ? "light" : "dark"); }
        catch (IOException error) { ShowError("Theme setting not saved", error.Message); }
    }

    private void ApplyTheme(bool useLightTheme)
    {
        var dictionaries = Application.Current.Resources.MergedDictionaries;
        ResourceDictionary? light = dictionaries.FirstOrDefault(dictionary => dictionary.Source == LauncherEntry.LightThemeUri);
        if (useLightTheme && light is null)
            dictionaries.Add(new ResourceDictionary { Source = LauncherEntry.LightThemeUri });
        else if (!useLightTheme && light is not null)
            dictionaries.Remove(light);
    }

    private void UpdatePlayMode()
    {
        if (HostModePanel is null || JoinModePanel is null) return; // Checked may fire during InitializeComponent
        bool hosting = HostModeRadio.IsChecked == true;
        HostModePanel.Visibility = hosting ? Visibility.Visible : Visibility.Collapsed;
        JoinModePanel.Visibility = hosting ? Visibility.Collapsed : Visibility.Visible;
    }

    private void GameRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (fifa20 is null) return;   // during InitializeComponent
        try { fifa20.SaveSettings(s => s["selectedGame"] = Is21 ? "21" : "20"); } catch (IOException) { }
        lastError = "";
        RefreshAccounts();
        JoinCodeTextBox_TextChanged(this, null!);
        Render();
        RefreshLog();
    }

    private void RefreshGameFiles()
    {
        string p20 = fifa20.GamePath, p21 = fifa21.GamePath;
        // Settings rows: the path and whether the game is there; the Play page's chip: found, or where to set it.
        Fifa20PathTextBox.Text = p20.Length == 0 ? "Not set: choose FIFA20.exe." : File.Exists(p20) ? $"{p20} · found" : $"{p20} · not found";
        Fifa21PathTextBox.Text = p21.Length == 0 ? "Not set: choose FIFA21.exe." : File.Exists(p21) ? $"{p21} · found" : $"{p21} · not found";
        Fifa20GameState.Text = File.Exists(p20) ? "✓  Game found" : "FIFA20.exe not found · set it in Settings";
        Fifa21GameState.Text = File.Exists(p21) ? "✓  Game found" : "FIFA21.exe not found · set it in Settings";
        foreach ((TextBlock state, bool found) in new[] { (Fifa20GameState, File.Exists(p20)), (Fifa21GameState, File.Exists(p21)) })
        {
            state.Foreground = found ? Success : Warning;
        }
        RenderHero();
    }

    // ------------------------------------------------------------------ network mode

    private NetworkMode SelectedNetwork => ZeroTierModeRadio.IsChecked == true ? NetworkMode.ZeroTier : NetworkMode.Lan;

    private void NetworkMode_Checked(object sender, RoutedEventArgs e)
    {
        if (fifa20 is null) return;   // during InitializeComponent
        try { fifa20.SaveSettings(s => s["networkMode"] = SelectedNetwork == NetworkMode.ZeroTier ? "zerotier" : "lan"); } catch (IOException) { }
        RefreshNetworkModeText();
    }

    private void RefreshNetworkModeText()
    {
        List<HostAddressOption> options = Fifa20OnlineManager.GetAddressOptions(SelectedNetwork);
        NetworkModeText.Text = options.Count > 0
            ? $"This PC: {options[0].Address} ({options[0].InterfaceName})"
            : SelectedNetwork == NetworkMode.ZeroTier ? "No ZeroTier address on this PC (join and authorize a network first)" : "No LAN connection";
    }

    // ------------------------------------------------------------------ launch via Steam

    private void SteamCheckBox_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            // Each game keeps its own setting; changing one never touches the other.
            if (sender == Fifa20SteamCheckBox) fifa20.LaunchViaSteam = Fifa20SteamCheckBox.IsChecked == true;
            else fifa21.LaunchViaSteam = Fifa21SteamCheckBox.IsChecked == true;
        }
        catch (IOException error) { ShowError("Setting not saved", error.Message); }
        RefreshSteamSettings();
    }

    /// <summary>Shows each game's saved Steam setting and, when on, what Steam would start (or why it cannot).</summary>
    private void RefreshSteamSettings()
    {
        foreach ((CheckBox box, TextBlock status, bool on, int game, string exe) in new[]
                 {
                     (Fifa20SteamCheckBox, Fifa20SteamStatus, fifa20.LaunchViaSteam, 20, fifa20.GamePath),
                     (Fifa21SteamCheckBox, Fifa21SteamStatus, fifa21.LaunchViaSteam, 21, fifa21.GamePath),
                 })
        {
            box.IsChecked = on;
            if (!on) { status.Text = "Off: the game is started directly."; status.Foreground = (Brush)FindResource("SecondaryText"); continue; }
            (SteamLaunch.Target? target, string? problem) = SteamLaunch.Resolve(game, exe);
            status.Text = target is not null ? $"On: Steam starts {target.Description}." : problem!.Split('\n')[0];
            status.Foreground = target is not null ? Success : Warning;
        }
    }

    // ------------------------------------------------------------------ accounts

    /// <summary>The selected game's saved account names (each game keeps its own list and selections).</summary>
    private AccountProfiles CurrentAccounts => Is21 ? fifa21.Accounts : fifa20.Accounts;

    /// <summary>Fills both account lists with the selected game's saved names and selects each action's last account.</summary>
    private void RefreshAccounts()
    {
        IReadOnlyList<string> accounts = CurrentAccounts.All();
        foreach ((ComboBox box, bool host) in new[] { (HostAccountComboBox, true), (GuestAccountComboBox, false) })
        {
            box.ItemsSource = accounts;
            box.Text = CurrentAccounts.Selected(host);
        }
    }

    /// <summary>The typed or chosen account, spelled as saved when it differs only in case (one account per name).</summary>
    private string ChosenAccount(ComboBox box)
    {
        string typed = box.Text.Trim();
        return CurrentAccounts.All().FirstOrDefault(name => string.Equals(name, typed, StringComparison.OrdinalIgnoreCase)) ?? typed;
    }

    // ------------------------------------------------------------------ Host & Play / Join & Play

    private bool ConfirmFirewall(string description) =>
        MessageBox.Show(this, description + "\n\nWindows will ask for administrator approval. Allow guests through Windows Firewall now?",
            "Anti Revival — Windows Firewall", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.Yes) == MessageBoxResult.Yes;

    private async void HostPlayButton_Click(object sender, RoutedEventArgs e)
    {
        if (busy || VpsEdition.Enabled) return;   // the VPS edition never hosts on this PC
        HostAddressOption? lan = Fifa20OnlineManager.GetAddressOptions(SelectedNetwork).FirstOrDefault();
        if (lan is null) { ShowError("No network", Fifa20OnlineManager.NoAddressMessage(SelectedNetwork)); return; }
        string account = ChosenAccount(HostAccountComboBox);
        if (AccountProfiles.Problem(account) is { } problem) { ShowError("Account name needed", problem); HostAccountComboBox.Focus(); return; }
        if (Is21)
        {
            await RunAsync(() => fifa21.HostAndPlayAsync(lan, Fifa20Active, ConfirmFirewall, account));
            RefreshAccounts();
            return;
        }
        if (Fifa21Active) { ShowError("FIFA 21 is running", "A FIFA 21 session is active. Press Stop & restore first."); return; }
        await RunAsync(() => fifa20.HostAndPlayAsync(lan, account, ConfirmFirewall));
        RefreshAccounts();
    }

    private async void JoinPlayButton_Click(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        string code = VpsEdition.Enabled ? VpsEdition.Code(Is21) : JoinCodeTextBox.Text.Trim();
        if (code.Length == 0)
        {
            ShowError("Code needed", VpsEdition.Enabled ? "This launcher was built without the server's address. Ask for a new launcher."
                : "Paste the code the host gave you, then press Join & Play.");
            return;
        }
        string account = ChosenAccount(GuestAccountComboBox);
        if (AccountProfiles.Problem(account) is { } problem) { ShowError("Account name needed", problem); GuestAccountComboBox.Focus(); return; }
        if (Is21)
        {
            await RunAsync(() => fifa21.GuestAndPlayAsync(code, Fifa20Active, SelectedNetwork, account, null));
            RefreshAccounts();
            return;
        }
        JoinTarget target;
        try { target = JoinTarget.Parse(code); }
        catch (FormatException error) { ShowError("That code is not valid", error.Message); return; }
        if (Fifa21Active) { ShowError("FIFA 21 is running", "A FIFA 21 session is active. Press Stop & restore first."); return; }
        await RunAsync(() => fifa20.GuestAndPlayAsync(target, SelectedNetwork, account));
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
        }, stopping: true);
    }

    private async Task RunAsync(Func<Task> work, bool stopping = false)
    {
        busy = true;
        lastError = "";
        Render();
        try { await work(); }
        catch (Exception error)
        {
            // The failed step is already in the list with its reason; keep the full message too.
            lastError = error.Message;
            (Is21 ? (Action<string>)fifa21.Log : fifa20.Log)("Action failed: " + error.Message);
        }
        finally
        {
            busy = false;
            Render();
            RefreshLog();
        }
    }

    // ------------------------------------------------------------------ invite

    private void CopyInviteButton_Click(object sender, RoutedEventArgs e)
    {
        if (InviteCodeTextBox.Text.Length == 0) return;
        try { Clipboard.SetText(InviteCodeTextBox.Text); InviteHelpText.Text = "Code copied. Send it to your friend; they paste it under Join & Play."; }
        catch (System.Runtime.InteropServices.ExternalException) { InviteHelpText.Text = "The clipboard is busy; try again."; }
    }

    private void JoinCodeTextBox_TextChanged(object sender, TextChangedEventArgs? e)
    {
        string text = JoinCodeTextBox.Text.Trim();
        if (text.Length == 0) { JoinCodeHint.Text = Is21 ? "FIFA 21 codes look like AR21:192.168.1.20,203.0.113.5" : "FIFA 20 codes look like AR20:192.168.1.20,…:44322:…"; return; }
        try
        {
            if (Is21)
            {
                var invite = Fifa21OnlineManager.ParseInvite(text);
                JoinCodeHint.Text = invite.Anchor is null
                    ? "An IP alone cannot authenticate. Paste the host's current FIFA 21 invite code."
                    : $"FIFA 21 host · will try {string.Join(", ", invite.Hosts)}";
            }
            else
            {
                JoinTarget target = JoinTarget.Parse(text);
                JoinCodeHint.Text = !target.HasPin || !target.HasPass
                    ? "An IP alone cannot authenticate. Paste the host's full FIFA 20 invite code."
                    : target.IsAccountCode ? $"FIFA 20 host · will try {string.Join(", ", target.Hosts)} · you choose the account"
                    : target.HasPass ? $"FIFA 20 personal pass (older code: the host chose its account) · will try {string.Join(", ", target.Hosts)}"
                    : "This code has no account part. Ask the host for the current code.";
            }
            JoinCodeHint.Foreground = (Brush)FindResource("SecondaryText");
        }
        catch (FormatException error) { JoinCodeHint.Text = error.Message; JoinCodeHint.Foreground = Warning; }
    }

    // ------------------------------------------------------------------ rendering

    private void Render()
    {
        bool anyActive = Fifa20Active || Fifa21Active;
        IReadOnlyList<ServiceCheck> steps = Is21 ? fifa21.PlaySteps : fifa20.PlaySteps;
        string role = Is21 ? fifa21.PlayRole : fifa20.PlayRole;
        string game = Is21 ? "FIFA 21" : "FIFA 20";

        StepsList.ItemsSource = steps.Select(step => new StepRow(step.Name, step.Detail,
            step.Ok ? "OK" : step.Required ? "FAILED" : step.Detail.StartsWith("…", StringComparison.Ordinal) ? "WORKING" : "WARNING",
            step.Ok ? Success : step.Required ? Danger : step.Detail.StartsWith("…", StringComparison.Ordinal) ? Warning : Warning)).ToList();
        SessionTitleText.Text = role.Length > 0 ? $"{game} · {role}" : "Nothing running";
        NavSessionText.Text = anyActive ? SessionTitleText.Text : "Nothing running";

        ServiceCheck? failed = steps.LastOrDefault(s => s.Required && !s.Ok);
        ServiceCheck? connection = steps.LastOrDefault(s => s.Name == "Game connection");
        (SessionPillText.Text, SessionPillText.Foreground) =
            busy ? ("WORKING…", Warning)
            : failed is not null ? (failed.Detail.StartsWith("BLOCKED", StringComparison.Ordinal) ? "BLOCKED" : "FAILED", Danger)
            : connection is { Ok: true } ? ("GAME CONNECTED", Success)
            : anyActive ? ("SERVICES RUNNING", Success)
            : ("IDLE", Muted);
        SessionHintText.Text = busy ? "Working… each step below updates as it is checked."
            : failed is not null ? "A step failed. The reason is shown on that step; Stop & restore cleans up anything still running."
            : anyActive ? "Services are running. Stop & restore shuts them down and undoes the network changes."
            : VpsEdition.Enabled ? "Choose your account and press Play." : "Choose a game, then Host & Play or Join & Play. Every step below shows what was actually checked.";

        // Error panel: the failed step (plain language) plus any extra message.
        string errorText = failed?.Detail ?? lastError;
        ErrorPanel.Visibility = errorText.Length > 0 && !busy ? Visibility.Visible : Visibility.Collapsed;
        ErrorTitleText.Text = failed is not null ? $"{failed.Name} failed" : "Something failed";
        ErrorText.Text = errorText + $"\n\nLogs: {(Is21 ? fifa21.LogsRoot : fifa20.LogsRoot)}";

        // Invite panel: only while this game's host is running.
        bool hosting = Is21 ? fifa21.IsHostRunning : fifa20.IsHostRunning;
        InvitePanel.Visibility = hosting ? Visibility.Visible : Visibility.Collapsed;
        if (hosting)
        {
            // Both games: one code for every friend; each friend picks their own account in Join & Play.
            InviteCodeTextBox.Text = Is21 ? fifa21.SessionCode : fifa20.HostAccountCode;
            InviteHelpText.Text = "Give this code to your friends. Each friend chooses their account in Join & Play; one account per name.";
        }

        HostAccountComboBox.IsEnabled = GuestAccountComboBox.IsEnabled = !busy && !anyActive;
        HostPlayButton.IsEnabled = !busy && !anyActive;
        JoinPlayButton.IsEnabled = !busy && !anyActive;
        StopButton.IsEnabled = !busy && (anyActive || fifa20.HostsRoutingActive || fifa21.HostsRoutingActive);
        Fifa20Radio.IsEnabled = Fifa21Radio.IsEnabled = !busy && !anyActive;
        RenderHero();
        NavSessionDot.Fill = connection is { Ok: true } || anyActive ? Success : failed is not null ? Danger : Muted;
        NavNetworkText.Text = $"{game} · {(SelectedNetwork == NetworkMode.ZeroTier ? "ZeroTier" : "LAN")}";
        // The relay is a FIFA 20 setting: shown only with FIFA 20 selected.
        // The VPS edition never hosts, so it has no network choice and no FIFA 20 relay of its own.
        RelaySection.Visibility = Is21 || VpsEdition.Enabled ? Visibility.Collapsed : Visibility.Visible;
        NetworkRow.Visibility = VpsEdition.Enabled ? Visibility.Collapsed : Visibility.Visible;
        CleanupLabel.Margin = Is21 ? new Thickness(0, 0, 0, 6) : new Thickness(0, 12, 0, 6);
        LanModeRadio.IsEnabled = ZeroTierModeRadio.IsEnabled = !busy && !anyActive;
        HostPlayButton.Content = busy ? "WORKING…" : "HOST & PLAY";
        JoinPlayButton.Content = busy ? "WORKING…" : VpsEdition.Enabled ? "PLAY" : "JOIN & PLAY";
    }

    /// <summary>Refreshes the compact Play page summary for the selected game and account.</summary>
    private void RenderHero()
    {
        if (HeroTitle is null) return;   // during InitializeComponent
        bool fifa21Selected = Fifa21Radio.IsChecked == true;
        HeroTitle.Text = fifa21Selected ? "FIFA 21 Ultimate Team" : "FIFA 20 Ultimate Team";
        HeroSubtitle.Text = VpsEdition.Enabled ? "Online on the Anti Revival server" : fifa21Selected ? "Online with friends" : "FIFA 20 online matches";
        Fifa21GameState.Visibility = fifa21Selected ? Visibility.Visible : Visibility.Collapsed;
        Fifa20GameState.Visibility = fifa21Selected ? Visibility.Collapsed : Visibility.Visible;
        bool found = File.Exists(fifa21Selected ? fifa21.GamePath : fifa20.GamePath);
        HeroStateChip.Background = found ? SuccessSurface : WarningSurface;
        HeroStateChip.BorderBrush = found ? SuccessBorder : WarningBorder;
        string account = (fifa21Selected ? fifa21.PlayRole : fifa20.PlayRole) == "Guest" ? GuestAccountComboBox.Text : HostAccountComboBox.Text;
        HeroAccountText.Text = account.Trim().Length > 0 ? $"Account: {account.Trim()}" : "No account chosen yet";
    }

    private void ShowError(string title, string text)
    {
        lastError = text;
        ErrorTitleText.Text = title;
        ErrorText.Text = text;
        ErrorPanel.Visibility = Visibility.Visible;
    }

    private void RefreshLog()
    {
        string text = Is21 ? fifa21.ReadLogTail() : fifa20.ReadLogTail();
        if (ActivityLogTextBox.Text == text) return;
        ActivityLogTextBox.Text = text.Length == 0 ? "Activity will appear here." : text;
        ActivityLogTextBox.ScrollToEnd();
    }

    // ------------------------------------------------------------------ advanced

    private void BrowseFifa20Button_Click(object sender, RoutedEventArgs e) => BrowseGame("FIFA20.exe", path => fifa20.SaveGamePath(path));
    private void BrowseFifa21Button_Click(object sender, RoutedEventArgs e) => BrowseGame("FIFA21.exe", path => fifa21.SaveGamePath(path));

    private void BrowseGame(string exe, Action<string> save)
    {
        var dialog = new OpenFileDialog { Title = $"Select {exe}", Filter = $"{exe}|{exe}", CheckFileExists = true };
        if (dialog.ShowDialog(this) != true) return;
        try { save(dialog.FileName); RefreshGameFiles(); RefreshSteamSettings(); }
        catch (Exception error) when (error is InvalidOperationException or IOException) { ShowError("Wrong file", error.Message); }
    }

    private void SaveRelayButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            fifa20.SaveRelaySettings(RelayAddressTextBox.Text, RelayTokenBox.Password);
            RelayStatusText.Text = RelayAddressTextBox.Text.Trim().Length > 0
                ? $"Relay {RelayAddressTextBox.Text.Trim()} saved. FIFA 20 Host & Play uses it only when the relay accepts this PC."
                : "Relay cleared.";
        }
        catch (Exception error) when (error is InvalidOperationException or IOException) { RelayStatusText.Text = error.Message; }
    }

    private async void RemoveFirewallButton_Click(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        await RunAsync(async () =>
        {
            string a = await fifa20.RemoveFirewallAsync();
            int b = await HostFirewall.RemoveAsync(Fifa21OnlineManager.FirewallGroup);
            fifa20.Log(a + (b == 0 ? " FIFA 21 rules removed." : $" FIFA 21 rule removal returned {b}."));
        });
    }

    private void OpenLogsButton_Click(object sender, RoutedEventArgs e)
    {
        string folder = Is21 ? fifa21.LogsRoot : fifa20.LogsRoot;
        Directory.CreateDirectory(folder);
        Process.Start(new ProcessStartInfo { FileName = folder, UseShellExecute = true });
    }

    // ------------------------------------------------------------------ window

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (Fifa20Active || Fifa21Active)
        {
            if (MessageBox.Show(this, "A session is running. Closing stops the services, removes the router mappings and restores the hosts file.\n\nClose anyway?",
                    "Anti Revival — Stop session?", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            {
                e.Cancel = true;
                return;
            }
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
        // Nothing of this launcher's is in use any more; other launchers may now clean up what they share with it.
        InstanceRegistry.Current.ReleaseAll();
    }

    /// <summary>Keeps the window inside the screen on small or scaled displays.</summary>
    private void FitToWorkArea()
    {
        Rect area = SystemParameters.WorkArea;
        MinWidth = Math.Min(MinWidth, area.Width);
        MinHeight = Math.Min(MinHeight, area.Height);
        Width = Math.Min(Width, area.Width - 24);
        Height = Math.Min(Height, area.Height - 24);
        Left = area.Left + (area.Width - Width) / 2;
        Top = area.Top + (area.Height - Height) / 2;
    }

    private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || e.ButtonState != MouseButtonState.Pressed) return;
        DependencyObject? source = e.OriginalSource as DependencyObject;
        while (source is not null && !ReferenceEquals(source, sender))
        {
            if (source is ButtonBase) return;
            source = source is Visual ? VisualTreeHelper.GetParent(source) : LogicalTreeHelper.GetParent(source);
        }
        if (e.ClickCount == 2)
        {
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            return;
        }
        if (WindowState == WindowState.Normal) DragMove();
    }

    private void MinimizeButton_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void MaximizeButton_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        bool maximized = WindowState == WindowState.Maximized;
        MaximizeButton.Content = maximized ? "❐" : "□";
        MaximizeButton.ToolTip = maximized ? "Restore down" : "Maximize";
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
}
