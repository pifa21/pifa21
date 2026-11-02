using Microsoft.Win32;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace AntiRevival.Launcher;

/// <summary>
/// The Anti Revival launcher: choose FIFA 21 or FIFA 20 and an account, press Play. Every match and club is on the
/// Anti Revival VPS (the server codes are built in, see <see cref="VpsEdition"/>); this PC never hosts.
/// Pages: Play, Overview (the account's matches, from the server), Settings (Steam, game files), Diagnostics.
/// </summary>
public partial class PlayWindow : Window
{
    private readonly Fifa20OnlineManager fifa20;
    private readonly Fifa21OnlineManager fifa21;
    private readonly DispatcherTimer refreshTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private bool busy;
    private string lastError = "";
    private JsonObject? overview;
    private readonly Version? runningVersion;
    private UpdateCheck.Release? availableUpdate;

    private sealed record StepRow(string Name, string Detail, Brush Brush);

    private Brush Brush(string key) => (Brush)FindResource(key);
    private bool Is21 => Fifa21Radio.IsChecked == true;
    private string GameName => Is21 ? "FIFA 21" : "FIFA 20";
    private bool Fifa20Active => fifa20.IsHostRunning || fifa20.IsGuestRunning;
    private bool Fifa21Active => fifa21.IsHostRunning || fifa21.IsGuestConnected;
    private AccountProfiles Accounts => Is21 ? fifa21.Accounts : fifa20.Accounts;

    public PlayWindow(string runtimeRoot)
    {
        InitializeComponent();
        runningVersion = RuntimeStore.ReadVersion(runtimeRoot)?.Version;
        VersionText.Text = runningVersion is null ? "" : "v" + runningVersion;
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
        RefreshSettings();

        refreshTimer.Tick += (_, _) => { if (!busy) Render(); };
        refreshTimer.Start();
        Render();
        UpdateStatusText.Text = $"You have version {runningVersion}.";
        Loaded += async (_, _) =>
        {
            // Accounts the owner added in Anti Revival Tools appear without a launcher update.
            if (UpdateCheck.ServerAddress() is { } host && await AccountProfiles.RefreshServerAccountsAsync($"http://{host}/launcher/accounts.json"))
                RefreshAccounts();
            await CheckForUpdatesAsync(announce: true);
        };
    }

    // ------------------------------------------------------------------ updates

    private async void CheckUpdatesButton_Click(object sender, RoutedEventArgs e) => await CheckForUpdatesAsync(announce: false, manual: true);

    /// <summary>Asks the server for the current version; a newer one shows the banner (and, at start, a message).</summary>
    private async Task CheckForUpdatesAsync(bool announce, bool manual = false)
    {
        CheckUpdatesButton.IsEnabled = false;
        UpdateStatusText.Text = "Checking…";
        try
        {
            UpdateCheck.Release latest = await UpdateCheck.LatestAsync();
            bool newer = UpdateCheck.IsNewer(latest, runningVersion);
            availableUpdate = newer ? latest : null;
            UpdateStatusText.Text = newer ? $"Version {latest.Version} is available (you have {runningVersion}). Download and install it."
                                          : $"You have the latest version ({runningVersion}).";
            UpdateBanner.Visibility = newer ? Visibility.Visible : Visibility.Collapsed;
            if (newer)
            {
                UpdateBannerTitle.Text = $"Anti Revival {latest.Version} is available";
                UpdateBannerText.Text = (latest.Notes.Length > 0 ? latest.Notes + " " : "") + "It installs itself when the launcher starts; if that did not work, download it and run it once: it replaces this launcher.";
                if (announce || manual)
                {
                    if (MessageBox.Show(this, $"Anti Revival {latest.Version} is available. You have {runningVersion}.\n\n" +
                                              (latest.Notes.Length > 0 ? latest.Notes + "\n\n" : "") +
                                              "It could not install itself (no internet or no write access to the launcher's folder). Download it now? Run it once and it replaces this launcher.",
                            "Anti Revival — update available", MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes)
                        OpenDownload();
                }
            }
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or InvalidDataException or InvalidOperationException or System.Text.Json.JsonException)
        {
            UpdateStatusText.Text = $"You have version {runningVersion}. Could not check for updates: {(error is HttpRequestException or TaskCanceledException ? "the server did not answer." : error.Message)}";
            if (manual) MessageBox.Show(this, UpdateStatusText.Text, "Anti Revival");
        }
        finally { CheckUpdatesButton.IsEnabled = true; }
        if (manual && availableUpdate is null && UpdateStatusText.Text.StartsWith("You have the latest", StringComparison.Ordinal))
            MessageBox.Show(this, UpdateStatusText.Text, "Anti Revival");
    }

    private void DownloadUpdateButton_Click(object sender, RoutedEventArgs e) => OpenDownload();

    private void OpenDownload()
    {
        if (availableUpdate is null) return;
        Process.Start(new ProcessStartInfo { FileName = availableUpdate.Download, UseShellExecute = true });
    }

    // ------------------------------------------------------------------ navigation and game

    private async void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (PlayPage is null) return;   // during InitializeComponent
        PlayPage.Visibility = NavPlay.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        OverviewPage.Visibility = NavOverview.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        SettingsPage.Visibility = NavSettings.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        DiagnosticsPage.Visibility = NavDiagnostics.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (NavOverview.IsChecked == true) await LoadOverviewAsync(fetch: true);
        if (NavSettings.IsChecked == true) RefreshSettings();
    }

    private async void Game_Checked(object sender, RoutedEventArgs e)
    {
        if (fifa20 is null) return;   // during InitializeComponent
        try { fifa20.SaveSettings(s => s["selectedGame"] = Is21 ? "21" : "20"); } catch (IOException) { }
        lastError = "";
        RefreshAccounts();
        Render();
        if (NavOverview.IsChecked == true) { overview = null; await LoadOverviewAsync(fetch: true); }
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

    // ------------------------------------------------------------------ play

    private async void PlayButton_Click(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        string code = VpsEdition.Code(Is21);
        if (code.Length == 0) { Fail("This launcher was built without the server's address. Ask the owner for a new launcher."); return; }
        string account = ChosenAccount();
        if (AccountProfiles.Problem(account) is { } problem) { Fail(problem); AccountComboBox.Focus(); return; }
        // A VPN tunnel on this PC would carry every game packet through its proxy (seconds of lag): route the server around it.
        if (UpdateCheck.ServerAddress() is { } server && await NetworkPath.KeepServerOutsideTunnelAsync(server) is { } direct)
            (Is21 ? (Action<string>)fifa21.Log : fifa20.Log)((direct.Ok ? "Direct route: " : "Direct route not set: ") + direct.Detail);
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
        await RunAsync(StopAllAsync);
    }

    private async Task StopAllAsync()
    {
        var messages = new List<string>();
        if (Fifa20Active || fifa20.HostsRoutingActive) messages.Add(await fifa20.StopPlayAsync());
        if (Fifa21Active || fifa21.HostsRoutingActive) messages.Add(await fifa21.StopPlayAsync());
        string problem = string.Join(" ", messages.Where(m => !m.StartsWith("Stopped", StringComparison.Ordinal)));
        if (problem.Length > 0) throw new InvalidOperationException(problem);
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

        GameTitle.Text = $"{GameName} Ultimate Team";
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
        (NavStatusText.Text, NavDot.Fill) = anyActive ? ($"{(Fifa21Active ? "FIFA 21" : "FIFA 20")} running", Brush("SuccessBrush"))
                                                      : ("Nothing running", Brush("MutedBrush"));

        bool found = File.Exists(Is21 ? fifa21.GamePath : fifa20.GamePath);
        GameMissingRow.Visibility = found ? Visibility.Collapsed : Visibility.Visible;
        GameMissingText.Text = $"{(Is21 ? "FIFA21.exe" : "FIFA20.exe")} was not found on this PC.";

        AccountComboBox.IsEnabled = Fifa20Radio.IsEnabled = Fifa21Radio.IsEnabled = !busy && !anyActive;
        PlayButton.IsEnabled = !busy && !anyActive && found;
        PlayButton.Content = busy ? "WORKING…" : "PLAY";
        StopButton.Visibility = anyActive || fifa20.HostsRoutingActive || fifa21.HostsRoutingActive ? Visibility.Visible : Visibility.Collapsed;
        StopButton.IsEnabled = !busy;
    }

    // ------------------------------------------------------------------ overview

    private async void RefreshOverviewButton_Click(object sender, RoutedEventArgs e) => await LoadOverviewAsync(fetch: true);

    private void OverviewAccount_Changed(object sender, SelectionChangedEventArgs e) => RenderOverview();

    private async Task LoadOverviewAsync(bool fetch)
    {
        OverviewTitle.Text = $"{GameName} Overview";
        bool canFetch = Is21 ? fifa21.CanFetchOverview : fifa20.CanFetchOverview;
        string? problem = null;
        if (fetch && canFetch)
        {
            RefreshOverviewButton.IsEnabled = false;
            OverviewSourceText.Text = "Loading from the Anti Revival server…";
            try { overview = Is21 ? await fifa21.FetchOverviewAsync() : await fifa20.FetchOverviewAsync(); }
            catch (Exception error) when (error is InvalidOperationException or HttpRequestException or TaskCanceledException or IOException
                                              or InvalidDataException or System.Text.Json.JsonException)
            {
                problem = error is HttpRequestException or TaskCanceledException ? "The server did not answer." : error.Message;
            }
            finally { RefreshOverviewButton.IsEnabled = true; }
        }
        overview ??= Is21 ? fifa21.LoadOverviewCache() : fifa20.LoadOverviewCache();
        string saved = overview is not null && DateTimeOffset.TryParse(overview["fetchedAt"]?.GetValue<string>(), out var at)
            ? $"Updated {at.LocalDateTime:g}." : "";
        OverviewSourceText.Text = problem is not null ? $"{problem} {(saved.Length > 0 ? "Showing the saved copy. " + saved : "")}"
            : !canFetch ? $"FIFA 20 results load while you play. {saved}"
            : saved;

        string? keep = OverviewAccountComboBox.SelectedItem as string ?? ChosenAccount();
        List<string> names = OverviewAccounts().Select(a => Str(a, "name")).Where(n => n.Length > 0).ToList();
        OverviewAccountComboBox.ItemsSource = names;
        OverviewAccountComboBox.SelectedItem = names.FirstOrDefault(n => string.Equals(n, keep, StringComparison.OrdinalIgnoreCase)) ?? names.FirstOrDefault();
        RenderOverview();
    }

    private IEnumerable<JsonObject> OverviewAccounts() => (overview?["data"]?["accounts"] as JsonArray ?? []).OfType<JsonObject>();

    private void RenderOverview()
    {
        OverviewStats.Children.Clear();
        OverviewMatches.Children.Clear();
        JsonObject? account = OverviewAccounts().FirstOrDefault(a => Str(a, "name") == OverviewAccountComboBox.SelectedItem as string);
        if (account is null)
        {
            OverviewMatches.Children.Add(Note(overview is null ? "No results yet." : "This account has no club on the server yet. Play once with it."));
            return;
        }
        JsonObject history = account["history"] as JsonObject ?? new JsonObject();
        long played = Int(history, "played"), won = Int(history, "won");
        OverviewStats.Children.Add(StatTile("MATCHES", played.ToString(CultureInfo.CurrentCulture)));
        OverviewStats.Children.Add(StatTile("RECORD", $"{won}-{Int(history, "draw")}-{Int(history, "loss")}"));
        OverviewStats.Children.Add(StatTile("WIN RATE", played == 0 ? "—" : $"{100.0 * won / played:0}%"));
        OverviewStats.Children.Add(StatTile("GOALS", $"{Int(history, "goalsFor")} : {Int(history, "goalsAgainst")}"));

        long clubId = Int(account, "clubId");
        var matches = (overview?["data"]?["matches"] as JsonArray ?? []).OfType<JsonObject>().Where(m => Int(m, "clubId") == clubId).Take(30).ToList();
        if (matches.Count == 0) OverviewMatches.Children.Add(Note("No recorded match yet."));
        foreach (JsonObject match in matches)
        {
            string when = DateTimeOffset.FromUnixTimeSeconds(Int(match, "playedAt")).LocalDateTime.ToString("dd MMM HH:mm", CultureInfo.CurrentCulture);
            string opponent = Str(match, "opponent") is { Length: > 0 } name ? name : "CPU / unknown";
            string outcome = Str(match, "outcome");
            var row = new Grid { Margin = new Thickness(0, 6, 0, 6) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(100) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(60) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
            string[] cells = [when, ModeName(Str(match, "mode")), $"vs {opponent}", $"{Int(match, "goalsFor")} - {Int(match, "goalsAgainst")}", outcome.Length > 0 ? outcome[..1].ToUpperInvariant() : ""];
            for (int i = 0; i < cells.Length; i++)
            {
                var text = new TextBlock { Text = cells[i], FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
                if (i == 4) text.Foreground = outcome.StartsWith('w') ? Brush("SuccessBrush") : outcome.StartsWith('l') ? Brush("DangerBrush") : Brush("WarningBrush");
                else if (i < 2) text.Foreground = Brush("SecondaryText");
                Grid.SetColumn(text, i);
                row.Children.Add(text);
            }
            OverviewMatches.Children.Add(row);
        }
    }

    private static string ModeName(string mode) => mode switch
    {
        "rivals" => "Division Rivals",
        "weekend_league" => "FUT Champions",
        "squad_battles" => "Squad Battles",
        _ => "Friendly / other",
    };

    private Border StatTile(string label, string value) => new()
    {
        Style = (Style)FindResource("CardBorderStyle"), Padding = new Thickness(14, 10, 14, 10), Margin = new Thickness(0, 0, 10, 0),
        Child = new StackPanel
        {
            Children =
            {
                new TextBlock { Text = label, Style = (Style)FindResource("FieldLabelStyle") },
                new TextBlock { Text = value, FontSize = 20, FontWeight = FontWeights.Bold },
            },
        },
    };

    private TextBlock Note(string text) => new() { Text = text, FontSize = 12, Foreground = Brush("SecondaryText"), TextWrapping = TextWrapping.Wrap };
    private static string Str(JsonObject node, string key) => node[key] is JsonValue value && value.TryGetValue(out string? text) ? text : "";
    private static long Int(JsonObject node, string key) => node[key] is JsonValue value && value.TryGetValue(out long number) ? number : 0;

    // ------------------------------------------------------------------ settings

    private void RefreshSettings()
    {
        foreach ((CheckBox box, TextBlock status, TextBlock path, bool on, int game, string exe) in new[]
                 {
                     (Fifa21SteamCheckBox, Fifa21SteamStatus, Fifa21PathText, fifa21.LaunchViaSteam, 21, fifa21.GamePath),
                     (Fifa20SteamCheckBox, Fifa20SteamStatus, Fifa20PathText, fifa20.LaunchViaSteam, 20, fifa20.GamePath),
                 })
        {
            box.IsChecked = on;
            path.Text = exe.Length == 0 ? "Not set." : File.Exists(exe) ? exe : $"{exe} (not found)";
            if (!on) { status.Text = "Off: the launcher starts the game directly."; status.Foreground = Brush("SecondaryText"); continue; }
            (SteamLaunch.Target? target, string? problem) = SteamLaunch.Resolve(game, exe);
            status.Text = target is not null ? $"On: Steam starts {target.Description}." : problem!.Split('\n')[0];
            status.Foreground = target is not null ? Brush("SuccessBrush") : Brush("WarningBrush");
        }
    }

    private void SteamCheckBox_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (sender == Fifa20SteamCheckBox) fifa20.LaunchViaSteam = Fifa20SteamCheckBox.IsChecked == true;
            else fifa21.LaunchViaSteam = Fifa21SteamCheckBox.IsChecked == true;
        }
        catch (IOException error) { MessageBox.Show(this, error.Message, "Anti Revival — setting not saved"); }
        RefreshSettings();
    }

    private void BrowseGameButton_Click(object sender, RoutedEventArgs e)
    {
        bool game21 = (sender as FrameworkElement)?.Tag as string is { } tag ? tag == "21" : Is21;
        string exe = game21 ? "FIFA21.exe" : "FIFA20.exe";
        var dialog = new OpenFileDialog { Title = $"Select {exe}", Filter = $"{exe}|{exe}", CheckFileExists = true };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            if (game21) fifa21.SaveGamePath(dialog.FileName); else fifa20.SaveGamePath(dialog.FileName);
            lastError = "";
        }
        catch (Exception error) when (error is InvalidOperationException or IOException) { lastError = error.Message; }
        RefreshSettings();
        Render();
    }

    // ------------------------------------------------------------------ diagnostics

    private async void RunDiagnosticsButton_Click(object sender, RoutedEventArgs e)
    {
        RunDiagnosticsButton.IsEnabled = false;
        DiagnosticsTitle.Text = "Checking…";
        DiagnosticsList.ItemsSource = null;
        var steps = new List<ToolStep>();
        try
        {
            foreach ((string game, string exe) in new[] { ("FIFA 21", fifa21.GamePath), ("FIFA 20", fifa20.GamePath) })
                steps.Add(new($"{game} game", File.Exists(exe) ? exe : exe.Length == 0 ? "Not set: Settings → Change…" : $"{exe} not found", File.Exists(exe)));

            // FIFA 21: the launcher's own server checks (the same ones Play runs).
            var (hosts, _, _) = Fifa21OnlineManager.ParseInvite(VpsEdition.Code(true));
            foreach (ServiceCheck check in await fifa21.CheckHostAsync(hosts[0]))
                steps.Add(new($"FIFA 21 {check.Name}", check.Detail, check.Ok ? true : check.Required ? false : null));

            // FIFA 20: the bridge every FIFA 20 player signs in through.
            JoinTarget target = JoinTarget.Parse(VpsEdition.Code(false));
            bool bridge = await NetProbe.IsTcpOpenAsync(target.Hosts[0], target.Port, 4000);
            steps.Add(new("FIFA 20 server", bridge ? $"{target.Hosts[0]}:{target.Port} answers" : $"{target.Hosts[0]}:{target.Port} did not answer", bridge));

            string[] vpn = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && (n.NetworkInterfaceType == NetworkInterfaceType.Tunnel
                    || System.Text.RegularExpressions.Regex.IsMatch(n.Description + " " + n.Name, "tun|tap|wireguard|wintun|zerotier|vpn", System.Text.RegularExpressions.RegexOptions.IgnoreCase)))
                .Select(n => n.Name).ToArray();
            var route = NetworkPath.RouteAdapter(hosts[0]);
            bool tunnelled = route is { } r && NetworkPath.IsTunnelAdapter(r.Name, r.Description);
            steps.Add(new("Route to server", route is null ? "Unknown." : tunnelled
                ? $"Through \"{route.Value.Name}\" (VPN/proxy): every game packet takes a detour (seconds of lag). Play adds a direct route (one Windows approval), or turn the VPN off."
                : $"Direct through \"{route.Value.Name}\"." + (vpn.Length > 0 ? $" The VPN ({string.Join(", ", vpn)}) stays on for everything else." : ""), tunnelled ? false : true));

            bool leftovers = !(Fifa20Active || Fifa21Active) && (HostsRouting.Fifa20.HasOurLines() || HostsRouting.Fifa21.HasOurLines());
            steps.Add(new("Hosts file", leftovers ? "Anti Revival lines are still in the hosts file with no game running: press Close game & clean up." : "Clean.", leftovers ? null : true));

            foreach ((string game, bool on, int number, string exe) in new[] { ("FIFA 21", fifa21.LaunchViaSteam, 21, fifa21.GamePath), ("FIFA 20", fifa20.LaunchViaSteam, 20, fifa20.GamePath) })
            {
                if (!on) { steps.Add(new($"{game} start", "Started directly (Steam off).", true)); continue; }
                (SteamLaunch.Target? steam, string? problem) = SteamLaunch.Resolve(number, exe);
                steps.Add(new($"{game} start", steam is not null ? $"Through Steam: {steam.Description}" : problem!.Split('\n')[0], steam is not null));
            }
        }
        catch (Exception error) { steps.Add(new("Diagnostics", error.Message, false)); }
        finally { RunDiagnosticsButton.IsEnabled = true; }
        DiagnosticsList.ItemsSource = steps.Select(step => new StepRow(step.Name, step.Detail,
            step.Ok == true ? Brush("SuccessBrush") : step.Ok == false ? Brush("DangerBrush") : Brush("WarningBrush"))).ToList();
        int problems = steps.Count(step => step.Ok == false);
        DiagnosticsTitle.Text = problems == 0 ? "No problems found." : $"{problems} problem(s) found.";
        fifa21.Log("Diagnostics: " + string.Join(" | ", steps.Select(step => $"{step.Name}={(step.Ok == true ? "ok" : step.Ok == false ? "problem" : "note")}")));
    }

    private async void CloseGameButton_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, "Close FIFA and every Anti Revival background task, and restore the hosts file?\n\nA match in progress is lost. Your clubs are not affected.",
                "Anti Revival", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        CloseGameButton.IsEnabled = false;
        try
        {
            List<ToolStep> steps = await SupportTools.CloseGameAsync(fifa20, fifa21);
            DiagnosticsList.ItemsSource = steps.Select(step => new StepRow(step.Name, step.Detail,
                step.Ok == true ? Brush("SuccessBrush") : step.Ok == false ? Brush("DangerBrush") : Brush("WarningBrush"))).ToList();
            DiagnosticsTitle.Text = "Close game & clean up: done.";
        }
        catch (Exception error) { DiagnosticsTitle.Text = "Close game & clean up failed: " + error.Message; }
        finally { CloseGameButton.IsEnabled = true; Render(); }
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
            if (source is ButtonBase or ComboBox or TextBox or ScrollBar) return;
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    private void MinimizeButton_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
}
