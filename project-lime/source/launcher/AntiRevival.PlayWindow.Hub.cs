using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Media;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Ellipse = System.Windows.Shapes.Ellipse;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace AntiRevival.Launcher;

/// <summary>
/// The Anti Grind hub in the launcher window (owner, 2026-11-06): Discord sign-in, the Home dashboard (Discord profile,
/// status, match, coins, stats, next tournament match), Tournaments (rules, applications, fixtures, scheduling, check-in),
/// Friends (by Discord username, presence, play together), match notifications with sound, and Discord Rich Presence.
/// Every time shown is converted from the server's UTC to this PC's time zone; countdowns use the server's clock.
/// </summary>
public partial class PlayWindow
{
    private sealed record PlayPlan(string Account, IReadOnlyList<string> Friends, string? PlayWith, long? FixtureId, string? FixtureLabel);

    private HubClient? hub;
    private JsonObject? dashboard;
    private JsonObject? tournaments;
    private JsonArray myFixtures = [];
    private long? selectedTournament;
    private long serverNow;
    private DateTime serverNowAt = DateTime.UtcNow;
    private string? pendingPlayWith;
    private string? fifa20PlayWith;              // FIFA 20's server holds a play-with for 10 minutes: renewed while it stands
    private DateTime fifa20PlayWithAt;
    private string? discordInvite;
    private NotificationLedger? ledger;
    private DiscordPresence? richPresence;
    private readonly DispatcherTimer hubTimer = new() { Interval = TimeSpan.FromSeconds(20) };
    private CancellationTokenSource? signInCancel;
    private int toastCount;
    private bool hubTickRunning;

    private long ServerNow => serverNow == 0 ? DateTimeOffset.UtcNow.ToUnixTimeSeconds() : serverNow + (long)(DateTime.UtcNow - serverNowAt).TotalSeconds;
    private bool SoundOn => fifa20.LoadSettings()["notificationSound"]?.GetValue<bool>() ?? true;

    // ------------------------------------------------------------------ sign-in

    private void InitHub()
    {
        // A sandbox launcher (ANTIREVIVAL_ROOT) may point at a test hub; a real install always uses the server's.
        string? testHub = AppPaths.IsSandbox ? Environment.GetEnvironmentVariable("ANTIGRIND_TEST_HUB") : null;
        hub = testHub is { Length: > 0 } ? new HubClient(testHub) : UpdateCheck.ServerAddress() is { } host ? new HubClient(host) : null;
        NotificationSoundCheckBox.IsChecked = SoundOn;
        hubTimer.Tick += async (_, _) => await HubTickAsync();
    }

    private async Task StartHubAsync()
    {
        _ = UpdateStatusBarAsync();
        if (hub is null)
        {
            ShowSignIn("This launcher was built without the server's address. Ask the owner for a new launcher.");
            SignInButton.IsEnabled = false;
            return;
        }
        try
        {
            JsonObject config = await hub.GetAsync("/api/auth/config");
            discordInvite = config["invite"]?.GetValue<string>();
            if (!hub.SignedIn && config["configured"]?.GetValue<bool>() == false)
            {
                ShowSignIn("Discord sign-in is not switched on yet on the Anti Grind server. Try again in a little while.", problem: true);
                return;
            }
        }
        catch (HubException) { }
        if (!hub.SignedIn) { ShowSignIn(""); return; }
        try
        {
            await RefreshDashboardAsync(throwOnError: true);
            ApplySignedIn();
        }
        catch (HubException error) when (error.Status == 401) { ShowSignIn("Your session ended. Sign in again."); }
        catch (HubException error)
        {
            // Offline: keep the saved identity so the player can still play; the hub pages say the server did not answer.
            ApplySignedIn();
            SetHomeMessage(error.Message);
        }
    }

    private const string DiscordInviteUrl = "https://discord.gg/Rwe7GNNUwK";

    private void ShowSignIn(string status, bool problem = false)
    {
        hubTimer.Stop();
        SignInOverlay.Visibility = Visibility.Visible;
        UserChip.Visibility = Visibility.Collapsed;
        GameSwitch.Visibility = Visibility.Hidden;
        SignInStatus.Text = status.Length > 0 ? status : "Ready. Connect your Discord account to continue.";
        SignInDot.Fill = problem ? Brush("DangerBrush") : status.Length > 0 ? Brush("WarningBrush") : Brush("SuccessBrush");
        Render();
    }

    private void ApplySignedIn()
    {
        SignInOverlay.Visibility = Visibility.Collapsed;
        GameSwitch.Visibility = Visibility.Visible;
        JsonObject? user = hub?.User;
        string id = user?["discordId"]?.GetValue<string>() ?? "user";
        ledger = new NotificationLedger(Path.Combine(AppPaths.Root, $"hub-notifications-{id}.txt"));
        UserChip.Visibility = Visibility.Visible;
        UserChipName.Text = DisplayName(user);
        SetAvatar(UserChipAvatar, user?["avatar"]?.GetValue<string>());
        SetAvatar(PlayAvatar, user?["avatar"]?.GetValue<string>());
        PlayUserName.Text = DisplayName(user);
        PlayUserDetail.Text = $"@{user?["username"]?.GetValue<string>()} · game account {hub?.Account}";
        DiscordAccountText.Text = $"Signed in as {DisplayName(user)} (@{user?["username"]?.GetValue<string>()}). Your clubs in both games belong to the game account '{hub?.Account}'.";
        richPresence ??= new DiscordPresence("1554984399089701005");
        hubTimer.Start();
        Render();
        _ = HubTickAsync();
    }

    private async void SignInButton_Click(object sender, RoutedEventArgs e)
    {
        if (hub is null) return;
        if (signInCancel is not null) { signInCancel.Cancel(); return; }
        signInCancel = new CancellationTokenSource();
        SignInButtonText.Text = "Cancel";
        SignInStatus.Text = "Your browser opens Discord. Approve Anti Grind there, then come back here.";
        SignInDot.Fill = Brush("WarningBrush");
        try
        {
            // The Discord account is the identity: the hub gives it its existing game account (the owner's links by Discord
            // username) or a new one. Nothing is chosen or typed here.
            await hub.SignInWithDiscordAsync(uri => Process.Start(new ProcessStartInfo { FileName = uri.AbsoluteUri, UseShellExecute = true }),
                signInCancel.Token);
            await RefreshDashboardAsync();
            ApplySignedIn();
        }
        catch (HubException error) { SignInStatus.Text = error.Message; SignInDot.Fill = Brush("DangerBrush"); }
        catch (OperationCanceledException) { SignInStatus.Text = "Sign-in cancelled."; SignInDot.Fill = Brush("MutedBrush"); }
        finally
        {
            signInCancel.Dispose();
            signInCancel = null;
            SignInButtonText.Text = "Connect Discord Account";
        }
    }

    private async void SignOutButton_Click(object sender, RoutedEventArgs e)
    {
        if (hub is not { SignedIn: true }) return;
        if (Fifa20Active || Fifa21Active) { MessageBox.Show(this, "Stop the game before signing out.", "Anti Grind"); return; }
        if (MessageBox.Show(this, "Sign out of Anti Grind on this PC?", "Anti Grind", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        await hub.SignOutAsync();
        dashboard = null;
        ShowSignIn("Signed out.");
    }

    private void UserChip_Click(object sender, MouseButtonEventArgs e) => NavHome.IsChecked = true;

    private void DiscordServerButton_Click(object sender, RoutedEventArgs e)
    {
        string? invite = dashboard?["discord"]?["invite"]?.GetValue<string>() ?? discordInvite ?? DiscordInviteUrl;
        if (invite is not { Length: > 0 } || !Uri.TryCreate(invite, UriKind.Absolute, out Uri? uri) || uri.Scheme != "https")
        {
            MessageBox.Show(this, "The Discord server link is not set on the server yet.", "Anti Grind");
            return;
        }
        Process.Start(new ProcessStartInfo { FileName = uri.AbsoluteUri, UseShellExecute = true });
    }

    private void StatusBarDiscord_Click(object sender, MouseButtonEventArgs e) => DiscordServerButton_Click(sender, e);

    /// <summary>The status bar: whether the server answers, how many players are online, and the round trip.</summary>
    private async Task UpdateStatusBarAsync()
    {
        if (hub is null) { StatusBarText.Text = "No server address in this launcher"; StatusBarDot.Fill = Brush("DangerBrush"); return; }
        var watch = Stopwatch.StartNew();
        try
        {
            JsonObject health = await hub.GetAsync("/api/health");
            long online = health["online"]?.GetValue<long>() ?? 0;
            StatusBarText.Text = $"Online  ·  {online} {(online == 1 ? "player" : "players")} on Anti Grind  ·  {watch.ElapsedMilliseconds} ms";
            StatusBarDot.Fill = Brush("SuccessBrush");
        }
        catch (HubException)
        {
            StatusBarText.Text = "Anti Grind server not reachable";
            StatusBarDot.Fill = Brush("DangerBrush");
        }
    }

    private void NotificationSoundCheckBox_Click(object sender, RoutedEventArgs e)
    {
        try { fifa20.SaveSettings(s => s["notificationSound"] = NotificationSoundCheckBox.IsChecked == true); }
        catch (IOException error) { MessageBox.Show(this, error.Message, "Anti Grind — setting not saved"); }
    }

    private void StopHub()
    {
        hubTimer.Stop();
        signInCancel?.Cancel();
        richPresence?.Dispose();
        if (hub is { SignedIn: true })
        {
            try { hub.PostAsync("/api/presence", new JsonObject { ["state"] = "offline" }).Wait(TimeSpan.FromSeconds(2)); }
            catch (AggregateException) { }
        }
    }

    // ------------------------------------------------------------------ the 20-second tick

    private async Task HubTickAsync()
    {
        if (hub is not { SignedIn: true } || hubTickRunning) return;
        hubTickRunning = true;
        try
        {
            await PollNotificationsAsync();      // first, so the dashboard lists them
            await UpdateStatusBarAsync();
            await RefreshDashboardAsync();
            bool inGame = Fifa20Active || Fifa21Active;
            bool inMatch = dashboard?["inMatch"]?.GetValue<bool>() == true;
            string game = Fifa21Active ? "fifa21" : Fifa20Active ? "fifa20" : (Is21 ? "fifa21" : "fifa20");
            try
            {
                await hub.PostAsync("/api/presence", new JsonObject
                {
                    ["state"] = inMatch ? "in_match" : inGame ? "in_game" : "launcher", ["game"] = inGame ? game : null,
                    ["detail"] = inGame ? (Fifa21Active ? "FIFA 21" : "FIFA 20") : "",
                });
            }
            catch (HubException) { }
            if (richPresence is not null)
                await richPresence.SetAsync(inGame ? $"{(Fifa21Active ? "FIFA 21" : "FIFA 20")} Ultimate Team" : "In the launcher",
                    inMatch ? "In a match" : inGame ? "In the menus" : "Online", dashboard?["discord"]?["invite"]?.GetValue<string>() ?? discordInvite);
            if (Fifa20Active && fifa20PlayWith is { Length: > 0 } with && DateTime.UtcNow - fifa20PlayWithAt > TimeSpan.FromMinutes(5))
            {
                try { await fifa20.FriendsAsync(playWith: with); fifa20PlayWithAt = DateTime.UtcNow; }
                catch (InvalidOperationException) { }
            }
            if (NavTournaments.IsChecked == true && selectedTournament is not null) await LoadTournamentsAsync(quiet: true);
            if (NavFriends.IsChecked == true) await LoadFriendsAsync();
        }
        finally { hubTickRunning = false; }
    }

    private async Task RefreshDashboardAsync(bool throwOnError = false)
    {
        if (hub is not { SignedIn: true }) return;
        try
        {
            dashboard = await hub.DashboardAsync();
            if (dashboard["serverTime"]?.GetValue<long>() is long now) { serverNow = now; serverNowAt = DateTime.UtcNow; }
        }
        catch (HubException error)
        {
            if (error.Status == 401) { ShowSignIn("Your session ended. Sign in again."); return; }
            if (throwOnError) throw;
            SetHomeMessage(error.Message);
            return;
        }
        RenderDashboard();
        UpdatePlayHeader();
    }

    // ------------------------------------------------------------------ Home: the dashboard

    private void SetHomeMessage(string text)
    {
        if (HomeContent.Children.Count == 0) HomeContent.Children.Add(Note(text));
    }

    private void RenderDashboard()
    {
        if (dashboard is null) return;
        HomeContent.Children.Clear();
        JsonObject user = dashboard["user"] as JsonObject ?? new JsonObject();
        JsonObject games = dashboard["games"] as JsonObject ?? new JsonObject();
        bool inMatch = dashboard["inMatch"]?.GetValue<bool>() == true;
        string presence = dashboard["presence"]?["state"]?.GetValue<string>() ?? "offline";
        bool inGame = Fifa20Active || Fifa21Active || presence is "in_game" or "in_match";

        // Profile card (Discord avatar and name, status, the match being played)
        var profile = new Grid();
        profile.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        profile.ColumnDefinitions.Add(new ColumnDefinition());
        profile.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        profile.Children.Add(Avatar(Str(user, "avatar"), 76));
        var who = new StackPanel { Margin = new Thickness(18, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        who.Children.Add(new TextBlock { Text = DisplayName(user), FontSize = 24, FontWeight = FontWeights.SemiBold, FontFamily = (FontFamily)FindResource("DisplayFont") });
        who.Children.Add(new TextBlock { Text = $"@{Str(user, "username")} · {Str(user, "account")}", FontSize = 12, Foreground = Brush("SecondaryText") });
        (string label, Brush color) = inMatch ? ("In a match", Brush("DangerBrush")) : inGame ? ("In game", Brush("WarningBrush")) : ("Online", Brush("SuccessBrush"));
        var status = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        status.Children.Add(Pill(label, color));
        string matchInfo = MatchInfo(games);
        if (matchInfo.Length > 0) status.Children.Add(new TextBlock { Text = matchInfo, FontSize = 12, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
        who.Children.Add(status);
        Grid.SetColumn(who, 1);
        profile.Children.Add(who);
        var actions = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        actions.Children.Add(Button("PLAY", (_, _) => NavPlay.IsChecked = true, primary: true, width: 150));
        actions.Children.Add(Button("Discord server", DiscordServerButton_Click, width: 150, margin: new Thickness(0, 8, 0, 0)));
        Grid.SetColumn(actions, 2);
        profile.Children.Add(actions);
        HomeContent.Children.Add(Card(profile));

        // Stats: coins and record in each game
        var stats = new UniformGrid { Columns = 4, Margin = new Thickness(0, 12, 0, 0) };
        foreach ((string key, string name) in new[] { ("fifa21", "FIFA 21"), ("fifa20", "FIFA 20") })
        {
            JsonObject g = games[key] as JsonObject ?? new JsonObject();
            JsonObject totals = g["totals"] as JsonObject ?? new JsonObject();
            bool hasClub = g["club"] is JsonObject;
            stats.Children.Add(StatTile($"{name} COINS", hasClub ? Int(g, "coins").ToString("N0", CultureInfo.CurrentCulture) : "—"));
            stats.Children.Add(StatTile($"{name} RECORD", hasClub ? $"{Int(totals, "won")}-{Int(totals, "drawn")}-{Int(totals, "lost")}" : "No club yet"));
        }
        HomeContent.Children.Add(stats);

        // The next tournament match
        if (dashboard["nextMatch"] is JsonObject next)
        {
            var panel = new StackPanel();
            panel.Children.Add(new TextBlock { Text = "NEXT TOURNAMENT MATCH", Style = (Style)FindResource("FieldLabelStyle") });
            panel.Children.Add(new TextBlock { Text = $"{Str(next, "tournament")} · {Str(next, "label")}", FontSize = 15, FontWeight = FontWeights.Bold });
            JsonObject? opp = next["opponent"] as JsonObject;
            var vs = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
            vs.Children.Add(new TextBlock { Text = "vs", FontSize = 13, Foreground = Brush("SecondaryText"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
            if (opp is not null)
            {
                vs.Children.Add(Avatar(Str(opp, "avatar"), 28));
                vs.Children.Add(new TextBlock { Text = $"{Str(opp, "teamName")} (@{Str(opp, "username")})", FontSize = 13, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) });
            }
            else vs.Children.Add(new TextBlock { Text = "to be decided", FontSize = 13 });
            panel.Children.Add(vs);
            long at = Int(next, "scheduledAt");
            panel.Children.Add(new TextBlock
            {
                Text = at > 0 ? $"{HubText.When(at)} ({HubText.Relative(at, ServerNow)}) · {Str(next, "game").Replace("fifa", "FIFA ")} · play before {HubText.When(Int(next, "deadline"))}"
                              : "Time not set yet: agree a time with your opponent in Tournaments.",
                FontSize = 12, Foreground = Brush("SecondaryText"), Margin = new Thickness(0, 8, 0, 0), TextWrapping = TextWrapping.Wrap,
            });
            panel.Children.Add(Button("Open tournament", (_, _) => { selectedTournament = Int(next, "tournamentId"); NavTournaments.IsChecked = true; }, width: 160, margin: new Thickness(0, 10, 0, 0)));
            HomeContent.Children.Add(Card(panel, accent: true));
        }

        // Friends and notifications
        JsonObject friends = dashboard["friends"] as JsonObject ?? new JsonObject();
        var social = new Grid { Margin = new Thickness(0, 12, 0, 0) };
        social.ColumnDefinitions.Add(new ColumnDefinition());
        social.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        social.ColumnDefinitions.Add(new ColumnDefinition());
        var friendPanel = new StackPanel();
        friendPanel.Children.Add(new TextBlock { Text = "FRIENDS", Style = (Style)FindResource("FieldLabelStyle") });
        friendPanel.Children.Add(new TextBlock { Text = $"{Int(friends, "online")} online of {Int(friends, "total")}", FontSize = 16, FontWeight = FontWeights.Bold });
        if (Int(friends, "requests") > 0)
            friendPanel.Children.Add(new TextBlock { Text = $"{Int(friends, "requests")} friend request(s) waiting", FontSize = 12, Foreground = Brush("WarningBrush") });
        friendPanel.Children.Add(Button("Friends", (_, _) => NavFriends.IsChecked = true, width: 120, margin: new Thickness(0, 10, 0, 0)));
        social.Children.Add(Card(friendPanel, margin: new Thickness(0)));
        var notePanel = new StackPanel();
        notePanel.Children.Add(new TextBlock { Text = "NOTIFICATIONS", Style = (Style)FindResource("FieldLabelStyle") });
        foreach (JsonObject n in recentNotifications.Take(5))
            notePanel.Children.Add(new TextBlock
            {
                Text = $"{Str(n, "title")}: {HubText.LocalTimes(Str(n, "body"))}", FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0),
                Foreground = n["readAt"] is null ? Brush("PrimaryText") : Brush("SecondaryText"),
            });
        if (recentNotifications.Count == 0) notePanel.Children.Add(Note("Nothing new."));
        var noteCard = Card(notePanel, margin: new Thickness(0));
        Grid.SetColumn(noteCard, 2);
        social.Children.Add(noteCard);
        HomeContent.Children.Add(social);
        HomeContent.Children.Add(new TextBlock
        {
            Text = $"Updates every 20 seconds · last {DateTime.Now:T}", FontSize = 11, Foreground = Brush("SecondaryText"), Margin = new Thickness(0, 10, 0, 0),
        });
        if (NavHome.IsChecked == true) _ = MarkNotificationsReadAsync();
    }

    private static string MatchInfo(JsonObject games)
    {
        foreach ((string key, string name) in new[] { ("fifa21", "FIFA 21"), ("fifa20", "FIFA 20") })
            if (games[key] is JsonObject g && g["inMatch"]?.GetValue<bool>() == true)
            {
                string opponent = g["match"]?["opponent"]?.GetValue<string>() ?? "";
                return opponent.Length > 0 ? $"{name} · vs {opponent}" : $"{name} match";
            }
        return "";
    }

    private void UpdatePlayHeader()
    {
        if (dashboard?["nextMatch"] is JsonObject next && Int(next, "scheduledAt") is long at and > 0
            && ServerNow >= at - 15 * 60 && ServerNow <= Int(next, "deadline") && Str(next, "status") is "scheduled" or "live")
        {
            PlayFixtureBanner.Visibility = Visibility.Visible;
            string game = Str(next, "game") == "fifa21" ? "FIFA 21" : "FIFA 20";
            PlayFixtureTitle.Text = $"Tournament match now: {Str(next, "tournament")}, {Str(next, "label")} vs {next["opponent"]?["username"]?.GetValue<string>()}";
            PlayFixtureText.Text = $"Choose {game}, press Play, then Online Friendlies{(Str(next, "houseRule") is { Length: > 0 } rule ? $" ({rule})" : "")}: you are paired only with your opponent. " +
                                   $"Play before {HubText.When(Int(next, "deadline"))} or the match is forfeited.";
        }
        else PlayFixtureBanner.Visibility = Visibility.Collapsed;
    }

    // ------------------------------------------------------------------ Play: the hub's plan for this game

    private async Task<PlayPlan?> PlayPlanAsync()
    {
        if (hub is not { SignedIn: true }) { Fail("Sign in with Discord first."); ShowSignIn(""); return null; }
        string game = Is21 ? "fifa21" : "fifa20";
        try
        {
            JsonObject plan = await hub.GetAsync("/api/play/" + game);
            var friends = (plan["friends"] as JsonArray ?? []).Select(n => n?.GetValue<string>() ?? "").Where(n => n.Length > 0).ToList();
            JsonObject? fixture = plan["fixture"] as JsonObject;
            string? playWith = plan["playWith"]?.GetValue<string>() ?? pendingPlayWith;
            if (fixture is not null)
            {
                try { await hub.PostAsync($"/api/fixtures/{Int(fixture, "id")}/checkin"); }
                catch (HubException error) { (Is21 ? (Action<string>)fifa21.Log : fifa20.Log)("Tournament check-in: " + error.Message); }
            }
            return new PlayPlan(plan["account"]?.GetValue<string>() ?? hub.Account, friends, playWith, fixture is null ? null : Int(fixture, "id"), Str(fixture ?? [], "label"));
        }
        catch (HubException error)
        {
            if (error.Status == 401) { ShowSignIn("Your session ended. Sign in again."); return null; }
            // The hub is down: play with the linked account anyway (friends and tournaments wait for it).
            if (hub.Account.Length > 0) return new PlayPlan(hub.Account, [], pendingPlayWith, null, null);
            Fail(error.Message);
            return null;
        }
    }

    private async Task AfterPlayAsync(PlayPlan plan)
    {
        fifa20PlayWith = !Is21 ? plan.PlayWith : null;
        fifa20PlayWithAt = DateTime.UtcNow;
        if (plan.FixtureId is not null && (Fifa20Active || Fifa21Active))
            (Is21 ? (Action<string>)fifa21.Log : fifa20.Log)($"Tournament match {plan.FixtureLabel}: Online Friendlies pair you only with {plan.PlayWith}.");
        await HubTickAsync();
    }

    // ------------------------------------------------------------------ notifications (toast + sound, never twice)

    private List<JsonObject> recentNotifications = [];

    private async Task PollNotificationsAsync()
    {
        if (hub is not { SignedIn: true } || ledger is null) return;
        JsonObject reply;
        try { reply = await hub.GetAsync("/api/notifications?after=0"); }
        catch (HubException) { return; }
        if (reply["serverTime"]?.GetValue<long>() is long now) { serverNow = now; serverNowAt = DateTime.UtcNow; }
        JsonArray list = reply["notifications"] as JsonArray ?? [];
        recentNotifications = list.OfType<JsonObject>().ToList();
        int unread = recentNotifications.Count(n => n["readAt"] is null);
        UserChipBadge.Visibility = unread > 0 ? Visibility.Visible : Visibility.Collapsed;
        UserChipBadgeText.Text = unread > 9 ? "9+" : unread.ToString(CultureInfo.CurrentCulture);
        foreach (JsonObject n in ledger.TakeNew(list))
            ShowToast(Str(n, "title"), HubText.LocalTimes(Str(n, "body")), n["sound"]?.GetValue<long>() == 1, n["fixtureId"] is not null);
    }

    private async Task MarkNotificationsReadAsync()
    {
        long newest = recentNotifications.Where(n => n["readAt"] is null).Select(n => Int(n, "id")).DefaultIfEmpty(0).Max();
        if (newest == 0 || hub is null) return;
        try { await hub.PostAsync("/api/notifications/read", new JsonObject { ["upto"] = newest }); }
        catch (HubException) { }
    }

    private void ShowToast(string title, string body, bool sound, bool openTournaments)
    {
        if (sound && SoundOn) PlayNotificationSound();
        var area = SystemParameters.WorkArea;
        int slot = toastCount++ % 4;
        var toast = new Window
        {
            WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = Brushes.Transparent, Topmost = true, ShowActivated = false,
            ShowInTaskbar = false, Width = 360, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
        };
        var stack = new StackPanel();
        var head = new StackPanel { Orientation = Orientation.Horizontal };
        head.Children.Add(new Image { Source = new BitmapImage(new Uri("pack://application:,,,/AntiRevival.Launcher.App;component/assets/AntiRevivalLogo.png")), Width = 22, Height = 22 });
        head.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.Bold, FontSize = 14, Foreground = Brushes.White, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, MaxWidth = 290 });
        stack.Children.Add(head);
        stack.Children.Add(new TextBlock { Text = body, FontSize = 12.5, Foreground = new SolidColorBrush(Color.FromRgb(0xD6, 0xD6, 0xDA)), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) });
        toast.Content = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0x17, 0x13, 0x1F)), BorderBrush = new SolidColorBrush(Color.FromRgb(0x9B, 0x5C, 0xE0)),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12), Padding = new Thickness(16, 12, 16, 14), Child = stack, Cursor = Cursors.Hand,
        };
        toast.MouseLeftButtonUp += (_, _) =>
        {
            toast.Close();
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
            if (openTournaments) NavTournaments.IsChecked = true; else NavHome.IsChecked = true;
        };
        toast.Loaded += (_, _) =>
        {
            toast.Left = area.Right - toast.ActualWidth - 16;
            toast.Top = area.Bottom - (toast.ActualHeight + 12) * (slot + 1) - 4;
        };
        var close = new DispatcherTimer { Interval = TimeSpan.FromSeconds(12) };
        close.Tick += (_, _) => { close.Stop(); toast.Close(); };
        toast.Show();
        close.Start();
    }

    private static void PlayNotificationSound()
    {
        string media = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Media");
        foreach (string name in new[] { "Windows Notify Calendar.wav", "Alarm01.wav", "notify.wav" })
        {
            string path = Path.Combine(media, name);
            if (!File.Exists(path)) continue;
            try { new SoundPlayer(path).Play(); return; }
            catch (Exception error) when (error is InvalidOperationException or IOException or UnauthorizedAccessException) { }
        }
        SystemSounds.Exclamation.Play();
    }

    // ------------------------------------------------------------------ Tournaments

    private async void RefreshTournamentsButton_Click(object sender, RoutedEventArgs e) => await LoadTournamentsAsync();

    private async Task LoadTournamentsAsync(bool quiet = false)
    {
        if (hub is not { SignedIn: true })
        {
            TournamentList.Children.Clear();
            TournamentList.Children.Add(Note("Tournaments open when you are signed in with Discord."));
            return;
        }
        try
        {
            tournaments = await hub.GetAsync("/api/tournaments");
            JsonObject fixtures = await hub.GetAsync("/api/fixtures");
            myFixtures = fixtures["fixtures"] as JsonArray ?? [];
            if (fixtures["serverTime"]?.GetValue<long>() is long now) { serverNow = now; serverNowAt = DateTime.UtcNow; }
        }
        catch (HubException error)
        {
            if (!quiet) { TournamentList.Children.Clear(); TournamentList.Children.Add(Note(error.Message)); }
            return;
        }
        var list = (tournaments["tournaments"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        TournamentList.Children.Clear();
        if (list.Count == 0) TournamentList.Children.Add(Note("No tournament is open right now. Announcements come on the Discord server."));
        selectedTournament ??= list.FirstOrDefault() is { } first ? Int(first, "id") : null;
        foreach (JsonObject t in list)
        {
            long id = Int(t, "id");
            var item = new StackPanel();
            item.Children.Add(new TextBlock { Text = Str(t, "name"), FontSize = 13.5, FontWeight = FontWeights.Bold, TextTrimming = TextTrimming.CharacterEllipsis });
            item.Children.Add(new TextBlock { Text = $"{GameLabel(Str(t, "game"))} · {StatusLabel(Str(t, "status"))} · {Int(t, "teamCount")}/{Int(t, "maxTeams")} teams", FontSize = 11, Foreground = Brush("SecondaryText") });
            if (t["myApplication"] is JsonObject mine)
                item.Children.Add(new TextBlock { Text = "You: " + Str(mine, "status"), FontSize = 11, Foreground = Str(mine, "status") == "approved" ? Brush("SuccessBrush") : Brush("WarningBrush") });
            var card = new Border
            {
                Child = item, Padding = new Thickness(12, 10, 12, 10), Margin = new Thickness(0, 0, 0, 8), CornerRadius = new CornerRadius(10), Cursor = Cursors.Hand,
                Background = id == selectedTournament ? Brush("ThemeBrush_FF1A1424_Background") : Brush("PanelBackground"),
                BorderBrush = id == selectedTournament ? Brush("ThemeBrush_FF9B5CE0_BorderBrush") : Brush("SubtleBorder"), BorderThickness = new Thickness(1),
            };
            card.MouseLeftButtonUp += (_, _) => { selectedTournament = id; _ = LoadTournamentsAsync(quiet: true); };
            TournamentList.Children.Add(card);
        }
        if (list.FirstOrDefault(t => Int(t, "id") == selectedTournament) is { } chosen) await RenderTournamentAsync(Int(chosen, "id"));
        else TournamentDetail.Children.Clear();
    }

    private async Task RenderTournamentAsync(long id)
    {
        JsonObject t;
        try { t = await hub!.GetAsync($"/api/tournaments/{id}"); }
        catch (HubException error) { TournamentDetail.Children.Clear(); TournamentDetail.Children.Add(Note(error.Message)); return; }
        TournamentDetail.Children.Clear();
        string status = Str(t, "status");

        var head = new StackPanel();
        head.Children.Add(new TextBlock { Text = Str(t, "name"), FontSize = 24, FontWeight = FontWeights.SemiBold, FontFamily = (FontFamily)FindResource("DisplayFont"), TextWrapping = TextWrapping.Wrap });
        var tags = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        tags.Children.Add(Pill(StatusLabel(status), status == "running" ? Brush("SuccessBrush") : status == "registration" ? Brush("WarningBrush") : Brush("MutedBrush")));
        foreach (string tag in new[] { GameLabel(Str(t, "game")), HubText.KindName(Str(t, "kind")), HubText.FormatName(Str(t, "format")),
                                       Str(t, "houseRule") is { Length: > 0 } rule ? rule : "", $"{Int(t, "matchWindowMinutes")}-minute match window" }.Where(x => x.Length > 0))
            tags.Children.Add(Pill(tag, Brush("MutedBrush")));
        head.Children.Add(tags);
        if (t["winner"] is JsonObject winner)
            head.Children.Add(new TextBlock { Text = $"🏆 Winner: {Str(winner, "teamName")} (@{Str(winner, "username")})", FontSize = 15, FontWeight = FontWeights.Bold, Foreground = Brush("SuccessBrush"), Margin = new Thickness(0, 10, 0, 0) });
        if (Int(t, "startsAt") > 0) head.Children.Add(new TextBlock { Text = "Starts " + HubText.When(Int(t, "startsAt")) + " (your time)", FontSize = 12, Foreground = Brush("SecondaryText"), Margin = new Thickness(0, 4, 0, 0) });
        TournamentDetail.Children.Add(Card(head));

        if (Str(t, "rules").Length > 0)
        {
            var rules = new StackPanel();
            rules.Children.Add(new TextBlock { Text = "RULES", Style = (Style)FindResource("FieldLabelStyle") });
            rules.Children.Add(new TextBlock { Text = Str(t, "rules"), FontSize = 12.5, TextWrapping = TextWrapping.Wrap });
            TournamentDetail.Children.Add(Card(rules));
        }

        // Application
        var apply = new StackPanel();
        apply.Children.Add(new TextBlock { Text = "YOUR ENTRY", Style = (Style)FindResource("FieldLabelStyle") });
        if (t["myApplication"] is JsonObject mine)
        {
            string s = Str(mine, "status");
            apply.Children.Add(new TextBlock
            {
                Text = s switch
                {
                    "approved" => Int(mine, "eliminated") == 1 || mine["eliminated"]?.GetValue<bool>() == true ? $"{Str(mine, "teamName")}: eliminated." : $"{Str(mine, "teamName")}: approved. You are in.",
                    "pending" => $"{Str(mine, "teamName")}: waiting for an administrator.",
                    "rejected" => $"{Str(mine, "teamName")}: not accepted. {Str(mine, "note")}",
                    _ => $"{Str(mine, "teamName")}: {s}.",
                },
                FontSize = 13, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap,
                Foreground = s == "approved" ? Brush("SuccessBrush") : s == "rejected" ? Brush("DangerBrush") : Brush("WarningBrush"),
            });
            if (status == "registration" && s is "pending" or "approved")
                apply.Children.Add(Button("Withdraw", async (_, _) => await TournamentActionAsync($"/api/tournaments/{id}/withdraw", null), width: 120, margin: new Thickness(0, 10, 0, 0)));
        }
        bool canApply = status == "registration" && (t["myApplication"] is not JsonObject applied || Str(applied, "status") == "withdrawn");
        if (canApply)
        {
            var row = new Grid { Margin = new Thickness(0, 6, 0, 0) };
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var team = new TextBox { Style = (Style)FindResource("SettingsTextBoxStyle"), Height = 36, Text = hub?.User?["username"]?.GetValue<string>() ?? "", ToolTip = "Your team name (2-30 characters)" };
            row.Children.Add(team);
            var button = Button("APPLY", async (_, _) => await TournamentActionAsync($"/api/tournaments/{id}/apply", new JsonObject { ["teamName"] = team.Text.Trim() }), primary: true, width: 120, margin: new Thickness(10, 0, 0, 0));
            Grid.SetColumn(button, 1);
            row.Children.Add(button);
            apply.Children.Add(new TextBlock { Text = "Team name", FontSize = 11.5, Foreground = Brush("SecondaryText") });
            apply.Children.Add(row);
        }
        else if (t["myApplication"] is null)
            apply.Children.Add(Note(status == "running" ? "Applications are closed: the draw is made." : "Applications are not open."));
        TournamentDetail.Children.Add(Card(apply));

        // My matches in this tournament: time, check-in, proposals
        var mine2 = myFixtures.OfType<JsonObject>().Where(f => Int(f, "tournamentId") == id).ToList();
        if (mine2.Count > 0)
        {
            var panel = new StackPanel();
            panel.Children.Add(new TextBlock { Text = "YOUR MATCHES", Style = (Style)FindResource("FieldLabelStyle") });
            foreach (JsonObject f in mine2) panel.Children.Add(MyFixture(f));
            TournamentDetail.Children.Add(Card(panel, accent: true));
        }

        // Standings and fixtures
        if (t["standings"] is JsonObject standings)
            foreach ((string name, JsonNode? rows) in standings)
                TournamentDetail.Children.Add(Card(StandingsTable(name, rows as JsonArray ?? [])));
        if (t["fixtures"] is JsonArray fixtures && fixtures.Count > 0)
        {
            var panel = new StackPanel();
            panel.Children.Add(new TextBlock { Text = "FIXTURES AND RESULTS", Style = (Style)FindResource("FieldLabelStyle") });
            string lastLabel = "";
            foreach (JsonObject f in fixtures.OfType<JsonObject>())
            {
                string group = Str(f, "stage") == "knockout" ? Str(f, "label") : Str(f, "label").Split(',')[0];
                if (group != lastLabel)
                {
                    panel.Children.Add(new TextBlock { Text = group, FontSize = 12.5, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 10, 0, 2) });
                    lastLabel = group;
                }
                panel.Children.Add(FixtureRow(f));
            }
            TournamentDetail.Children.Add(Card(panel));
        }
        else if (t["teams"] is JsonArray teams && teams.Count > 0)
        {
            var panel = new StackPanel();
            panel.Children.Add(new TextBlock { Text = $"TEAMS ({teams.Count})", Style = (Style)FindResource("FieldLabelStyle") });
            foreach (JsonObject team in teams.OfType<JsonObject>()) panel.Children.Add(TeamLine(team));
            TournamentDetail.Children.Add(Card(panel));
        }
    }

    private UIElement MyFixture(JsonObject f)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 6, 0, 8) };
        JsonObject? opp = f["opponent"] as JsonObject;
        panel.Children.Add(new TextBlock { Text = $"{Str(f, "label")} vs {(opp is null ? "to be decided" : $"{Str(opp, "teamName")} (@{Str(opp, "username")})")}", FontSize = 13.5, FontWeight = FontWeights.Bold });
        long at = Int(f, "scheduledAt");
        string status = Str(f, "status");
        panel.Children.Add(new TextBlock
        {
            Text = at > 0 ? $"{HubText.When(at)} · {HubText.Relative(at, ServerNow)} · play before {HubText.When(Int(f, "deadline"))} · {status}"
                          : $"No time yet · {status}",
            FontSize = 12, Foreground = Brush("SecondaryText"), TextWrapping = TextWrapping.Wrap,
        });
        bool checkedIn = f["checkedIn"]?[Str(f, "mySide")]?.GetValue<bool>() == true;
        var buttons = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        if (at > 0 && ServerNow >= at - 15 * 60 && ServerNow <= Int(f, "deadline") && status is "scheduled" or "live")
        {
            buttons.Children.Add(Button(checkedIn ? "PLAY (CHECKED IN)" : "CHECK IN & PLAY", (_, _) =>
            {
                (Str(f, "game") == "fifa21" ? Fifa21Radio : Fifa20Radio).IsChecked = true;
                NavPlay.IsChecked = true;
                PlayButton_Click(this, new RoutedEventArgs());
            }, primary: true, width: 180, margin: new Thickness(0, 0, 8, 0)));
        }
        foreach (JsonObject p in (f["proposals"] as JsonArray ?? []).OfType<JsonObject>())
        {
            long pid = Int(p, "id");
            if (p["mine"]?.GetValue<bool>() == true)
                panel.Children.Add(new TextBlock { Text = $"You proposed {HubText.When(Int(p, "at"))}: waiting for your opponent.", FontSize = 12, Foreground = Brush("WarningBrush") });
            else
            {
                panel.Children.Add(new TextBlock { Text = $"Your opponent proposes {HubText.When(Int(p, "at"))}.", FontSize = 12, Foreground = Brush("WarningBrush") });
                buttons.Children.Add(Button("Accept time", async (_, _) => await TournamentActionAsync($"/api/proposals/{pid}/accept", null), primary: true, width: 120, margin: new Thickness(0, 0, 8, 0)));
                buttons.Children.Add(Button("Decline", async (_, _) => await TournamentActionAsync($"/api/proposals/{pid}/decline", null), width: 90, margin: new Thickness(0, 0, 8, 0)));
            }
        }
        if (status is "pending" or "scheduled" && opp is not null)
        {
            var date = new TextBox { Style = (Style)FindResource("SettingsTextBoxStyle"), Text = DateTime.Today.AddDays(1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                                     Width = 110, Height = 34, Margin = new Thickness(0, 0, 6, 0), ToolTip = "Day (yyyy-MM-dd)" };
            var time = new TextBox { Style = (Style)FindResource("SettingsTextBoxStyle"), Text = "20:00", Width = 70, Height = 34, ToolTip = "Your time (24-hour)" };
            buttons.Children.Add(date);
            buttons.Children.Add(time);
            buttons.Children.Add(Button("Propose time", async (_, _) =>
            {
                if (!DateTime.TryParseExact(date.Text.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime day) || !TimeSpan.TryParseExact(time.Text.Trim(), ["h\\:mm", "hh\\:mm"], CultureInfo.InvariantCulture, out TimeSpan clock))
                {
                    MessageBox.Show(this, "Type the day as yyyy-MM-dd and the time as HH:mm (your time).", "Anti Grind");
                    return;
                }
                long epoch = new DateTimeOffset(DateTime.SpecifyKind(day.Date + clock, DateTimeKind.Local)).ToUnixTimeSeconds();
                await TournamentActionAsync($"/api/fixtures/{Int(f, "id")}/propose", new JsonObject { ["at"] = epoch });
            }, width: 120, margin: new Thickness(6, 0, 0, 0)));
        }
        panel.Children.Add(buttons);
        return panel;
    }

    private UIElement FixtureRow(JsonObject f)
    {
        var row = new Grid { Margin = new Thickness(0, 3, 0, 3) };
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(70) });
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
        string Name(JsonNode? team) => team is JsonObject o ? $"{Str(o, "teamName")}" : Str(f, "status") is "bye" or "void" ? "—" : "TBD";
        long winner = Int(f, "winner");
        var home = new TextBlock { Text = Name(f["home"]), FontSize = 12.5, TextTrimming = TextTrimming.CharacterEllipsis, HorizontalAlignment = HorizontalAlignment.Right,
                                   FontWeight = winner != 0 && winner == Int(f["home"] as JsonObject ?? [], "id") ? FontWeights.Bold : FontWeights.Normal };
        string score = f["homeGoals"] is JsonValue && f["awayGoals"] is JsonValue ? $"{Int(f, "homeGoals")} - {Int(f, "awayGoals")}" : Str(f, "status") == "bye" ? "bye" : "vs";
        var mid = new TextBlock { Text = score, FontSize = 12.5, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center };
        var away = new TextBlock { Text = Name(f["away"]), FontSize = 12.5, TextTrimming = TextTrimming.CharacterEllipsis,
                                   FontWeight = winner != 0 && winner == Int(f["away"] as JsonObject ?? [], "id") ? FontWeights.Bold : FontWeights.Normal };
        string state = Str(f, "status") switch
        {
            "scheduled" => HubText.When(Int(f, "scheduledAt")),
            "pending" => "time to be set",
            "live" => "being played",
            "played" => Str(f, "decidedBy") == "admin" ? "result (admin)" : "played",
            "forfeit" => "forfeit",
            "review" => "under review",
            "bye" => Str(f, "decidedBy") == "walkover" ? "walkover" : "bye",
            "void" => "void",
            _ => Str(f, "status"),
        };
        var info = new TextBlock { Text = state, FontSize = 11, Foreground = Brush("SecondaryText"), Margin = new Thickness(10, 0, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
        Grid.SetColumn(mid, 1);
        Grid.SetColumn(away, 2);
        Grid.SetColumn(info, 3);
        row.Children.Add(home);
        row.Children.Add(mid);
        row.Children.Add(away);
        row.Children.Add(info);
        if (Str(f, "note").Length > 0) row.ToolTip = Str(f, "note");
        return row;
    }

    private UIElement StandingsTable(string name, JsonArray rows)
    {
        var panel = new StackPanel();
        panel.Children.Add(new TextBlock { Text = name.ToUpperInvariant(), Style = (Style)FindResource("FieldLabelStyle") });
        var grid = new Grid();
        string[] heads = ["#", "Team", "P", "W", "D", "L", "GD", "Pts"];
        double[] widths = [24, 0, 30, 30, 30, 30, 40, 40];
        foreach (double w in widths) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = w == 0 ? new GridLength(1, GridUnitType.Star) : new GridLength(w) });
        void Cell(int r, int c, string text, bool bold = false)
        {
            if (grid.RowDefinitions.Count <= r) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var tb = new TextBlock { Text = text, FontSize = 12, FontWeight = bold ? FontWeights.Bold : FontWeights.Normal, Margin = new Thickness(0, 2, 0, 2), TextTrimming = TextTrimming.CharacterEllipsis };
            Grid.SetRow(tb, r);
            Grid.SetColumn(tb, c);
            grid.Children.Add(tb);
        }
        for (int c = 0; c < heads.Length; c++) Cell(0, c, heads[c], true);
        int i = 1;
        foreach (JsonObject row in rows.OfType<JsonObject>())
        {
            string team = row["team"] is JsonObject t ? Str(t, "teamName") : "?";
            string[] cells = [Int(row, "position").ToString(CultureInfo.CurrentCulture), team, $"{Int(row, "played")}", $"{Int(row, "won")}", $"{Int(row, "drawn")}", $"{Int(row, "lost")}", $"{Int(row, "gd")}", $"{Int(row, "points")}"];
            for (int c = 0; c < cells.Length; c++) Cell(i, c, cells[c], c == 7);
            i++;
        }
        panel.Children.Add(grid);
        return panel;
    }

    private UIElement TeamLine(JsonObject team)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 4) };
        row.Children.Add(Avatar(Str(team, "avatar"), 24));
        row.Children.Add(new TextBlock { Text = $"{Str(team, "teamName")}  @{Str(team, "username")}", FontSize = 12.5, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
        return row;
    }

    private async Task TournamentActionAsync(string path, JsonObject? body)
    {
        try { await hub!.PostAsync(path, body); }
        catch (HubException error) { MessageBox.Show(this, error.Message, "Anti Grind"); }
        await LoadTournamentsAsync(quiet: true);
    }

    // ------------------------------------------------------------------ Friends

    private async void AddFriendButton_Click(object sender, RoutedEventArgs e) => await AddFriendAsync();

    private async void FriendNameBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) await AddFriendAsync();
    }

    private async Task AddFriendAsync()
    {
        string name = FriendNameBox.Text.Trim();
        if (name.Length == 0 || hub is null) return;
        try
        {
            JsonObject reply = await hub.PostAsync("/api/friends", new JsonObject { ["username"] = name });
            FriendNameBox.Text = "";
            if (reply["state"]?.GetValue<string>() == "pending") MessageBox.Show(this, $"Friend request sent to {name}.", "Anti Grind");
        }
        catch (HubException error) { MessageBox.Show(this, error.Message, "Anti Grind"); }
        await LoadFriendsAsync();
    }

    private async Task LoadFriendsAsync()
    {
        if (hub is not { SignedIn: true })
        {
            FriendsList.Children.Clear();
            FriendsList.Children.Add(Note("Friends open when you are signed in with Discord."));
            return;
        }
        JsonObject reply;
        try { reply = await hub.GetAsync("/api/friends"); }
        catch (HubException error) { FriendsList.Children.Clear(); FriendsList.Children.Add(Note(error.Message)); return; }
        FriendsList.Children.Clear();
        var friends = (reply["friends"] as JsonArray ?? []).OfType<JsonObject>().OrderBy(f => Str(f, "state") == "accepted" ? 1 : 0).ToList();
        if (friends.Count == 0) FriendsList.Children.Add(Note("No friends yet. Add someone by their Discord username."));
        foreach (JsonObject f in friends)
        {
            string id = Str(f, "discordId"), state = Str(f, "state"), account = Str(f, "account");
            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(Avatar(Str(f, "avatar"), 40));
            var who = new StackPanel { Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            who.Children.Add(new TextBlock { Text = Str(f, "globalName") is { Length: > 0 } g ? g : Str(f, "username"), FontSize = 14, FontWeight = FontWeights.Bold });
            string presence = f["presence"]?["state"]?.GetValue<string>() ?? "offline";
            bool inMatch = presence == "in_match" || (f["games"] as JsonObject)?.Select(kv => kv.Value?["inMatch"]?.GetValue<bool>() == true).Any(x => x) == true;
            (string label, Brush color) = state == "incoming" ? ("Wants to be your friend", Brush("WarningBrush"))
                : state == "outgoing" ? ("Request sent", Brush("MutedBrush"))
                : inMatch ? ("In a match", Brush("DangerBrush"))
                : presence == "in_game" ? ($"In {f["presence"]?["detail"]?.GetValue<string>() ?? "game"}", Brush("WarningBrush"))
                : presence == "launcher" ? ("Online", Brush("SuccessBrush"))
                : ("Offline", Brush("MutedBrush"));
            var line = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
            line.Children.Add(Pill(label, color));
            line.Children.Add(new TextBlock { Text = $"@{Str(f, "username")}{(account.Length > 0 ? " · " + account : "")}", FontSize = 11.5, Foreground = Brush("SecondaryText"), Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
            who.Children.Add(line);
            Grid.SetColumn(who, 1);
            row.Children.Add(who);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            if (state == "incoming")
            {
                buttons.Children.Add(Button("Accept", async (_, _) => await FriendActionAsync(() => hub.PostAsync($"/api/friends/{id}/accept")), primary: true, width: 90));
                buttons.Children.Add(Button("Decline", async (_, _) => await FriendActionAsync(() => hub.DeleteAsync($"/api/friends/{id}")), width: 90, margin: new Thickness(8, 0, 0, 0)));
            }
            else if (state == "outgoing")
                buttons.Children.Add(Button("Cancel", async (_, _) => await FriendActionAsync(() => hub.DeleteAsync($"/api/friends/{id}")), width: 90));
            else
            {
                bool chosen = string.Equals(pendingPlayWith, account, StringComparison.OrdinalIgnoreCase);
                buttons.Children.Add(Button(chosen ? "Playing with" : "Play with", async (_, _) => await PlayWithAsync(chosen ? null : account), primary: !chosen, width: 120));
                buttons.Children.Add(Button("Remove", async (_, _) =>
                {
                    if (MessageBox.Show(this, $"Remove {Str(f, "username")} from your friends?", "Anti Grind", MessageBoxButton.YesNo) == MessageBoxResult.Yes)
                        await FriendActionAsync(() => hub.DeleteAsync($"/api/friends/{id}"));
                }, width: 90, margin: new Thickness(8, 0, 0, 0)));
            }
            Grid.SetColumn(buttons, 2);
            row.Children.Add(buttons);
            FriendsList.Children.Add(Card(row, margin: new Thickness(0, 0, 0, 8)));
        }
    }

    private async Task FriendActionAsync(Func<Task<JsonObject>> action)
    {
        try { await action(); }
        catch (HubException error) { MessageBox.Show(this, error.Message, "Anti Grind"); }
        await LoadFriendsAsync();
    }

    /// <summary>
    /// Play with a friend: online Friendlies then pair this player only with that friend (who must choose them too). FIFA 21
    /// claims again at once when it runs; FIFA 20 tells its server; otherwise the choice is used at the next Play.
    /// </summary>
    private async Task PlayWithAsync(string? account)
    {
        pendingPlayWith = account;
        try
        {
            if (Fifa21Active) { fifa21.ClaimPlayWith = account; await fifa21.RefreshClaimAsync(); }
            else if (Fifa20Active) { await fifa20.FriendsAsync(playWith: account ?? ""); fifa20PlayWith = account; fifa20PlayWithAt = DateTime.UtcNow; }
            MessageBox.Show(this, account is null ? "Online Friendlies pair you with anyone again (friends first)."
                : $"Choose Online Friendlies: you are paired only with {account} when they choose you too. " +
                  (Fifa20Active || Fifa21Active ? "" : "Press Play to start the game."), "Anti Grind");
        }
        catch (Exception error) when (error is InvalidOperationException or HubException) { MessageBox.Show(this, error.Message, "Anti Grind"); }
        await LoadFriendsAsync();
    }

    // ------------------------------------------------------------------ small builders


    private static string DisplayName(JsonObject? user) =>
        user?["globalName"]?.GetValue<string>() is { Length: > 0 } g ? g : user?["username"]?.GetValue<string>() ?? "";

    private static string GameLabel(string game) => game == "fifa21" ? "FIFA 21" : game == "fifa20" ? "FIFA 20" : game;

    private static string StatusLabel(string status) => status switch
    {
        "registration" => "Applications open",
        "running" => "In progress",
        "finished" => "Finished",
        "draft" => "Coming soon",
        "cancelled" => "Cancelled",
        _ => status,
    };

    private Border Card(UIElement child, bool accent = false, Thickness? margin = null) => new()
    {
        Style = (Style)FindResource("CardBorderStyle"), Padding = new Thickness(18, 14, 18, 14), Margin = margin ?? new Thickness(0, 0, 0, 12), Child = child,
        BorderBrush = accent ? Brush("ThemeBrush_FF9B5CE0_BorderBrush") : Brush("SubtleBorder"),
    };

    private Border Pill(string text, Brush color) => new()
    {
        CornerRadius = new CornerRadius(9), Padding = new Thickness(9, 2, 9, 3), Margin = new Thickness(0, 0, 6, 4), BorderBrush = color, BorderThickness = new Thickness(1),
        Child = new TextBlock { Text = text, FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = color },
    };

    private Button Button(string text, RoutedEventHandler click, bool primary = false, double width = double.NaN, Thickness? margin = null)
    {
        var button = new Button
        {
            Content = text, Height = 34, Width = width, Margin = margin ?? new Thickness(0), HorizontalAlignment = HorizontalAlignment.Left,
            Style = (Style)FindResource(primary ? "ActionButtonStyle" : "SettingsButtonStyle"),
        };
        button.Click += click;
        return button;
    }

    private static FrameworkElement Avatar(string url, double size)
    {
        var brush = new ImageBrush { Stretch = Stretch.UniformToFill };
        SetAvatar(brush, url);
        return new Ellipse { Width = size, Height = size, Fill = brush, VerticalAlignment = VerticalAlignment.Center };
    }

    private static void SetAvatar(ImageBrush brush, string? url)
    {
        if (url is not { Length: > 0 } || !Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || uri.Scheme != "https") return;
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.UriSource = uri;
            image.DecodePixelWidth = 128;
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.EndInit();
            brush.ImageSource = image;
        }
        catch (Exception error) when (error is NotSupportedException or IOException or UriFormatException) { }
    }
}
