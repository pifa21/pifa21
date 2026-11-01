using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;

namespace AntiRevival.Launcher;

/// <summary>
/// The left navigation's Overview and Settings pages: match history and statistics read from the FIFA 21 host, the repair
/// tools (<see cref="SupportTools"/>) and Check for Updates (finds a newer updater exe and runs it).
/// </summary>
public partial class MainWindow
{
    private string runtimeRootPath = "";
    private JsonObject? overview;
    private bool toolRunning;
    private string? updaterPath;

    // ------------------------------------------------------------------ navigation

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (PlayView is null || OverviewView is null || SettingsView is null) return;   // during InitializeComponent
        PlayView.Visibility = NavPlay.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        OverviewView.Visibility = NavOverview.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        SettingsView.Visibility = NavSettings.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (NavOverview.IsChecked == true) _ = LoadOverviewAsync(fetch: OverviewCanFetch);
        if (NavSettings.IsChecked == true) { ShowInstalledVersion(); _ = RefreshAdminPanelAsync(); _ = RefreshFifa20DatabaseAsync(); }
    }

    // ------------------------------------------------------------------ Overview

    private async void RefreshOverviewButton_Click(object sender, RoutedEventArgs e) => await LoadOverviewAsync(fetch: true);

    /// <summary>The Overview shows FIFA 21's host or FIFA 20's host (3.0.7), chosen by the switch under the title.</summary>
    private bool OverviewFifa20 => OverviewFifa20Radio?.IsChecked == true;
    private string OverviewGameName => OverviewFifa20 ? "FIFA 20" : "FIFA 21";
    private bool OverviewCanFetch => OverviewFifa20 ? fifa20.CanFetchOverview : fifa21.CanFetchOverview;

    private async void OverviewGame_Checked(object sender, RoutedEventArgs e)
    {
        if (OverviewView is null || NavOverview.IsChecked != true) return;
        overview = null;
        OverviewAccountComboBox.SelectedItem = null;
        await LoadOverviewAsync(fetch: OverviewCanFetch);
    }

    private void OverviewAccountComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e) => RenderOverview();

    private async Task LoadOverviewAsync(bool fetch)
    {
        string? problem = null;
        if (fetch)
        {
            RefreshOverviewButton.IsEnabled = false;
            OverviewSourceText.Text = "Loading from the host…";
            try { overview = OverviewFifa20 ? await fifa20.FetchOverviewAsync() : await fifa21.FetchOverviewAsync(); }
            catch (Exception error) when (error is InvalidOperationException or HttpRequestException or TaskCanceledException or IOException or InvalidDataException or System.Text.Json.JsonException)
            {
                problem = error is HttpRequestException or TaskCanceledException ? "The host did not answer the Overview request." : error.Message;
            }
            finally { RefreshOverviewButton.IsEnabled = true; }
        }
        overview ??= OverviewFifa20 ? fifa20.LoadOverviewCache() : fifa21.LoadOverviewCache();
        if (fetch && problem is null && overview is null) problem = "No data.";
        RenderOverviewSource(problem);
        FillOverviewAccounts();
        RenderOverview();
    }

    private void RenderOverviewSource(string? problem)
    {
        string saved = overview is not null && DateTimeOffset.TryParse(overview["fetchedAt"]?.GetValue<string>(), out var at)
            ? $"From {overview["source"]?.GetValue<string>() ?? "the host"}, {at.LocalDateTime:g}." : "";
        string live = OverviewCanFetch ? "" : $" Host or join a {OverviewGameName} session to load the latest results.";
        OverviewSourceText.Text = problem is not null
            ? $"{problem}{(saved.Length > 0 ? " Showing the saved copy. " + saved : "")}"
            : saved.Length > 0 ? saved + live : $"Match history comes from the {OverviewGameName} host's database." + live;
    }

    private void FillOverviewAccounts()
    {
        string? keep = OverviewAccountComboBox.SelectedItem as string;
        List<string> names = Accounts().Select(account => account.Str("name")).Where(name => name.Length > 0).ToList();
        OverviewAccountComboBox.ItemsSource = names;
        string preferred = keep ?? (OverviewFifa20 ? fifa20.SignedInName : fifa21.PlayRole == "Guest" ? GuestAccountComboBox.Text : HostAccountComboBox.Text);
        OverviewAccountComboBox.SelectedItem = names.FirstOrDefault(name => string.Equals(name, preferred, StringComparison.OrdinalIgnoreCase)) ?? names.FirstOrDefault();
    }

    /// <summary>
    /// The host's accounts worth showing: named ones, and any club with recorded matches. The server's automatic
    /// "Player123456" clubs (a game that joined without an account name) and the host's own default club are left out
    /// unless they played a recorded match.
    /// </summary>
    private IEnumerable<JsonObject> Accounts() => (overview?["data"]?["accounts"] as JsonArray ?? []).OfType<JsonObject>()
        .Where(account => (account.Obj("history")?.Int("played") ?? 0) > 0
            || !(System.Text.RegularExpressions.Regex.IsMatch(account.Str("name"), @"^Player\d{6}$") || account.Str("name") == "Anti Revival Host"));

    private IEnumerable<JsonObject> Matches() => (overview?["data"]?["matches"] as JsonArray ?? []).OfType<JsonObject>();

    private static string ModeName(string mode) => mode switch
    {
        "rivals" => "Division Rivals",
        "weekend_league" => "FUT Champions",
        "squad_battles" => "Squad Battles",
        _ => "Friendly / other",
    };

    private void RenderOverview()
    {
        JsonObject? account = Accounts().FirstOrDefault(a => a.Str("name") == OverviewAccountComboBox.SelectedItem as string);
        if (account is null)
        {
            OverviewContent.Visibility = Visibility.Collapsed;
            OverviewEmptyPanel.Visibility = Visibility.Visible;
            OverviewEmptyText.Text = overview is null
                ? $"No match data yet. Host or join a {OverviewGameName} session and open this page again: the Overview loads from the host. " +
                  "Matches are recorded from Anti Revival 3.0.0 on; earlier matches were never stored by the server, so they cannot be shown."
                : "The host has no named accounts yet. Play a session with an account name first.";
            return;
        }
        OverviewEmptyPanel.Visibility = Visibility.Collapsed;
        OverviewContent.Visibility = Visibility.Visible;
        long clubId = account.Int("clubId");
        JsonObject history = account.Obj("history") ?? new JsonObject();
        JsonObject record = account.Obj("record") ?? new JsonObject();
        long played = history.Int("played"), won = history.Int("won"), drawn = history.Int("draw"), lost = history.Int("loss");
        List<JsonObject> own = Matches().Where(match => match.Int("clubId") == clubId).ToList();

        // Summary: who, the all-time club record (every mode, also before match history existed), the last five results.
        OverviewAccountName.Text = account.Str("name");
        OverviewAvatarText.Text = account.Str("name") is { Length: > 0 } accountName ? accountName[..1].ToUpperInvariant() : "?";
        OverviewAccountSubtitle.Text = $"Club record {record.Int("won")}W {record.Int("draw")}D {record.Int("loss")}L (all-time, every mode)  ·  " +
                                       (played == 0 ? "no recorded match yet" : played == 1 ? "1 recorded match" : $"{played} recorded matches");
        OverviewFormPanel.Children.Clear();
        if (own.Count == 0) OverviewFormPanel.Children.Add(new TextBlock { Text = "—", FontSize = 12, Foreground = Muted, Margin = new Thickness(0, 4, 0, 0) });
        foreach (JsonObject match in own.Take(5)) OverviewFormPanel.Children.Add(ResultChip(match.Str("outcome"), new Thickness(6, 4, 0, 0)));

        // Headline numbers, one row.
        OverviewStatsGrid.Children.Clear();
        double rate = played == 0 ? 0 : (double)won / played;
        OverviewStatsGrid.Children.Add(StatTile("MATCHES", N(played), "recorded since 3.0.0"));
        OverviewStatsGrid.Children.Add(StatTile("RECORD", $"{won}-{drawn}-{lost}", "wins · draws · losses"));
        OverviewStatsGrid.Children.Add(StatTile("WIN RATE", played == 0 ? "—" : $"{100 * rate:0}%", played == 0 ? "no recorded match" : $"{won} of {played} won", played == 0 ? null : rate));
        OverviewStatsGrid.Children.Add(StatTile("GOALS", $"{history.Int("goalsFor")} : {history.Int("goalsAgainst")}",
            played == 0 ? "scored : conceded" : $"{(double)history.Int("goalsFor") / played:0.0} scored · {(double)history.Int("goalsAgainst") / played:0.0} conceded per match"));

        // By competition.
        CompetitionsPanel.Children.Clear();
        JsonObject byMode = account.Obj("byMode") ?? new JsonObject();
        var competitionRows = new[] { "rivals", "weekend_league", "squad_battles", "friendly" }
            .Where(mode => byMode.Obj(mode) is not null)
            .Select(mode => (Name: ModeName(mode), Totals: byMode.Obj(mode)!)).ToList();
        if (competitionRows.Count == 0) CompetitionsPanel.Children.Add(Note("No recorded Rivals, FUT Champions or Squad Battles match yet."));
        else
        {
            CompetitionsPanel.Children.Add(TableRow(ResultColumns, ["Competition", "P", "W", "D", "L", "Goals"], header: true));
            foreach ((string name, JsonObject totals) in competitionRows)
                CompetitionsPanel.Children.Add(TableRow(ResultColumns, [name, N(totals.Int("played")), N(totals.Int("won")), N(totals.Int("draw")), N(totals.Int("loss")),
                    $"{totals.Int("goalsFor")}:{totals.Int("goalsAgainst")}"]));
        }

        // Head-to-head against every other named account on this host.
        HeadToHeadPanel.Children.Clear();
        var others = Accounts().Where(a => a.Int("clubId") != clubId).ToList();
        if (others.Count == 0) HeadToHeadPanel.Children.Add(Note("No other accounts on this host."));
        else
        {
            HeadToHeadPanel.Children.Add(TableRow(ResultColumns, ["Opponent", "P", "W", "D", "L", "Goals"], header: true));
            foreach (JsonObject other in others)
            {
                List<JsonObject> versus = own.Where(match => match["opponentClubId"] is not null && match.Int("opponentClubId") == other.Int("clubId")).ToList();
                HeadToHeadPanel.Children.Add(TableRow(ResultColumns, [$"vs {other.Str("name")}", N(versus.Count),
                    N(versus.Count(m => m.Str("outcome") == "win")), N(versus.Count(m => m.Str("outcome") == "draw")), N(versus.Count(m => m.Str("outcome") == "loss")),
                    versus.Count == 0 ? "—" : $"{versus.Sum(m => m.Int("goalsFor"))}:{versus.Sum(m => m.Int("goalsAgainst"))}"], muted: versus.Count == 0));
            }
        }

        // Top scorers.
        TopScorersPanel.Children.Clear();
        List<JsonObject> scorers = (account["topScorers"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        if (scorers.Count == 0) TopScorersPanel.Children.Add(Note("No goals recorded for this club's players yet."));
        else
        {
            TopScorersPanel.Children.Add(TableRow(ScorerColumns, ["#", "Player", "Rating", "Goals", "Assists", "Games"], header: true));
            long most = Math.Max(1, scorers.Max(scorer => scorer.Int("goals")));
            foreach ((JsonObject scorer, int index) in scorers.Select((s, i) => (s, i)))
            {
                Border row = TableRow(ScorerColumns, [N(index + 1), scorer.Str("name"), scorer["rating"] is null ? "—" : N(scorer.Int("rating")),
                    N(scorer.Int("goals")), N(scorer.Int("assists")), N(scorer.Int("games"))], accent: index == 0);
                // A bar next to the goals, as long as this player's share of the top scorer's goals.
                var grid = (Grid)row.Child;
                var bar = new Grid { Width = 110, Height = 6, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 28, 0) };
                double share = (double)scorer.Int("goals") / most;
                bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(share, 0.0001), GridUnitType.Star) });
                bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(1 - share, 0.0001), GridUnitType.Star) });
                bar.Children.Add(new Border { Background = new SolidColorBrush(Color.FromRgb(0x9B, 0x5C, 0xE0)), CornerRadius = new CornerRadius(3) });
                var rest = new Border { Background = new SolidColorBrush(Color.FromRgb(0x1E, 0x1E, 0x24)), CornerRadius = new CornerRadius(3) };
                Grid.SetColumn(rest, 1);
                bar.Children.Add(rest);
                Grid.SetColumn(bar, 3);
                grid.Children.Insert(0, bar);
                TopScorersPanel.Children.Add(row);
            }
        }

        // Match history, newest first.
        MatchHistoryPanel.Children.Clear();
        MatchHistoryCountText.Text = own.Count == 0 ? "" : own.Count > 100 ? $"latest 100 of {own.Count}" : own.Count == 1 ? "1 match" : $"{own.Count} matches";
        if (own.Count == 0) MatchHistoryPanel.Children.Add(Note("No recorded matches for this account yet. Each finished match is added automatically."));
        else
        {
            MatchHistoryPanel.Children.Add(MatchHeader());
            foreach (JsonObject match in own.Take(100)) MatchHistoryPanel.Children.Add(MatchRow(match));
        }
    }

    private static string N(long value) => value.ToString(CultureInfo.CurrentCulture);

    /// <summary>
    /// Column widths of the result tables (name, P, W, D, L, goals), the top scorers (#, player, rating, goals, assists,
    /// games) and the match history (date, mode, opponent, score, result); 0 is the flexible column.
    /// </summary>
    private static readonly double[] ResultColumns = [0, 34, 34, 34, 34, 60];
    private static readonly double[] ScorerColumns = [30, 0, 64, 180, 64, 64];
    private static readonly double[] MatchColumns = [108, 128, 0, 70, 52];

    private static readonly SolidColorBrush RowLine = new(Color.FromRgb(0x20, 0x20, 0x26));

    /// <summary>One table row: the flexible column left-aligned, numbers right-aligned; a header row is small and muted.</summary>
    private Border TableRow(double[] widths, string[] cells, bool header = false, bool accent = false, bool muted = false)
    {
        var grid = new Grid();
        foreach (double width in widths)
            grid.ColumnDefinitions.Add(width == 0 ? new ColumnDefinition() : new ColumnDefinition { Width = new GridLength(width) });
        for (int column = 0; column < cells.Length; column++)
        {
            bool flexible = widths[column] == 0;
            var text = new TextBlock
            {
                Text = header ? cells[column].ToUpperInvariant() : cells[column],
                FontSize = header ? 9.5 : 12,
                FontWeight = header ? FontWeights.Bold : flexible ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = header || muted ? Muted
                    : accent && flexible ? (Brush)FindResource("AccentText")
                    : flexible ? (Brush)FindResource("PrimaryText") : (Brush)FindResource("SecondaryText"),
                HorizontalAlignment = flexible || column == 0 ? HorizontalAlignment.Left : HorizontalAlignment.Right,
                TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(text, column);
            grid.Children.Add(text);
        }
        return new Border { Padding = new Thickness(0, header ? 10 : 7, 0, header ? 6 : 7), Child = grid, BorderBrush = RowLine, BorderThickness = new Thickness(0, 0, 0, 1) };
    }

    private Border MatchHeader()
    {
        var grid = new Grid();
        foreach (double width in MatchColumns)
            grid.ColumnDefinitions.Add(width == 0 ? new ColumnDefinition() : new ColumnDefinition { Width = new GridLength(width) });
        foreach ((string title, int column, HorizontalAlignment align) in new[]
                 { ("DATE", 0, HorizontalAlignment.Left), ("MODE", 1, HorizontalAlignment.Left), ("OPPONENT · SCORERS", 2, HorizontalAlignment.Left),
                   ("SCORE", 3, HorizontalAlignment.Center), ("RESULT", 4, HorizontalAlignment.Right) })
        {
            var text = new TextBlock { Text = title, FontSize = 9.5, FontWeight = FontWeights.Bold, Foreground = Muted, HorizontalAlignment = align,
                Margin = column == 2 ? new Thickness(8, 0, 8, 0) : new Thickness(0) };
            Grid.SetColumn(text, column);
            grid.Children.Add(text);
        }
        return new Border { Padding = new Thickness(0, 10, 0, 6), Child = grid, BorderBrush = RowLine, BorderThickness = new Thickness(0, 0, 0, 1) };
    }

    /// <summary>A W / D / L chip in the result colours.</summary>
    private Border ResultChip(string outcome, Thickness margin) => new()
    {
        Width = 28, Height = 22, CornerRadius = new CornerRadius(6), Margin = margin, VerticalAlignment = VerticalAlignment.Center,
        Background = outcome == "win" ? Success : outcome == "loss" ? Danger : Warning,
        Child = new TextBlock
        {
            Text = outcome == "win" ? "W" : outcome == "loss" ? "L" : "D", FontSize = 11, FontWeight = FontWeights.Bold, Foreground = Brushes.Black,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        },
    };

    /// <summary>A headline number with its label, an optional share bar (the win rate) and a one-line explanation.</summary>
    private Border StatTile(string label, string value, string hint, double? bar = null)
    {
        var panel = new StackPanel();
        panel.Children.Add(new TextBlock { Text = label, FontSize = 10, FontWeight = FontWeights.Bold, Foreground = (Brush)FindResource("AccentText") });
        panel.Children.Add(new TextBlock { Text = value, FontSize = 24, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 4, 0, 0) });
        if (bar is { } share)
        {
            var track = new Grid { Height = 4, Margin = new Thickness(0, 6, 0, 2) };
            track.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(share, 0.0001), GridUnitType.Star) });
            track.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(1 - share, 0.0001), GridUnitType.Star) });
            track.Children.Add(new Border { Background = Success, CornerRadius = new CornerRadius(2) });
            var rest = new Border { Background = new SolidColorBrush(Color.FromRgb(0x2A, 0x2A, 0x30)), CornerRadius = new CornerRadius(2) };
            Grid.SetColumn(rest, 1);
            track.Children.Add(rest);
            panel.Children.Add(track);
        }
        panel.Children.Add(new TextBlock { Text = hint, FontSize = 10.5, Foreground = (Brush)FindResource("SecondaryText"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) });
        return new Border { Style = (Style)FindResource("CardBorderStyle"), Padding = new Thickness(16, 14, 16, 14), Margin = new Thickness(0, 0, 10, 10), Child = panel };
    }

    private TextBlock Note(string text) =>
        new() { Text = text, Margin = new Thickness(0, 8, 0, 0), FontSize = 11.5, Foreground = (Brush)FindResource("SecondaryText"), TextWrapping = TextWrapping.Wrap };

    private Border MatchRow(JsonObject match)
    {
        string outcome = match.Str("outcome");
        var grid = new Grid();
        foreach (double width in MatchColumns)
            grid.ColumnDefinitions.Add(width == 0 ? new ColumnDefinition() : new ColumnDefinition { Width = new GridLength(width) });
        void Add(UIElement element, int column) { Grid.SetColumn(element, column); grid.Children.Add(element); }
        string when = DateTimeOffset.FromUnixTimeSeconds(match.Int("playedAt")).LocalDateTime.ToString("dd MMM, HH:mm", CultureInfo.CurrentCulture);
        Add(new TextBlock { Text = when, FontSize = 11, Foreground = (Brush)FindResource("SecondaryText"), VerticalAlignment = VerticalAlignment.Center }, 0);
        Add(new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0x1B, 0x14, 0x24)), CornerRadius = new CornerRadius(6), Padding = new Thickness(8, 2, 8, 2),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = ModeName(match.Str("mode")), FontSize = 10.5, Foreground = (Brush)FindResource("AccentText") },
        }, 1);
        var middle = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 8, 0) };
        middle.Children.Add(new TextBlock { Text = match.Str("opponent") is { Length: > 0 } opponent ? $"vs {opponent}" : "vs CPU / unknown opponent", FontSize = 12, FontWeight = FontWeights.SemiBold });
        List<JsonObject> scorers = (match["scorers"] as JsonArray ?? []).OfType<JsonObject>().Where(s => s.Int("goals") > 0).ToList();
        if (scorers.Count > 0)
            middle.Children.Add(new TextBlock { Text = "⚽ " + string.Join(", ", scorers.Select(s => s.Int("goals") > 1 ? $"{s.Str("name")} ×{s.Int("goals")}" : s.Str("name"))),
                FontSize = 10.5, Foreground = (Brush)FindResource("SecondaryText"), TextWrapping = TextWrapping.Wrap });
        Add(middle, 2);
        Add(new TextBlock { Text = $"{match.Int("goalsFor")} - {match.Int("goalsAgainst")}", FontSize = 15, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center }, 3);
        Border chip = ResultChip(outcome, new Thickness(0));
        chip.HorizontalAlignment = HorizontalAlignment.Right;
        Add(chip, 4);
        return new Border { Padding = new Thickness(0, 9, 0, 9), BorderBrush = RowLine, BorderThickness = new Thickness(0, 0, 0, 1), Child = grid };
    }

    // ------------------------------------------------------------------ repair tools

    private async void DiagnoseButton_Click(object sender, RoutedEventArgs e) =>
        await RunToolAsync("Diagnose and fix", () => SupportTools.DiagnoseAndFixAsync(runtimeRootPath, fifa20, fifa21,
            Fifa20Active || Fifa21Active, JoinCodeTextBox.Text, Confirm));

    private async void FixButton_Click(object sender, RoutedEventArgs e) =>
        await RunToolAsync("Fix", () => SupportTools.FixAsync(runtimeRootPath, fifa20, fifa21, Fifa20Active || Fifa21Active, Confirm));

    private async void FixPortsButton_Click(object sender, RoutedEventArgs e) =>
        await RunToolAsync("Fix Ports", () => SupportTools.FixPortsAsync(fifa20, fifa21, Fifa20Active || Fifa21Active, Confirm));

    private async void FixConnectionButton_Click(object sender, RoutedEventArgs e) =>
        await RunToolAsync("Fix Connection", () => SupportTools.FixConnectionAsync(fifa20, fifa21, JoinCodeTextBox.Text));

    private async void CloseGameButton_Click(object sender, RoutedEventArgs e)
    {
        if (!Confirm("Close FIFA and every Anti Revival background task?\n\nA running Host or Join session is stopped first (the hosts file and router are restored). " +
                     "Unsaved progress inside a match in progress is lost. Your clubs and saved data are not affected."))
            return;
        await RunToolAsync("Close Game & Background Tasks", () => SupportTools.CloseGameAsync(fifa20, fifa21));
        Render();
    }

    private bool Confirm(string message) =>
        MessageBox.Show(this, message, "Anti Revival", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;

    private async Task RunToolAsync(string name, Func<Task<List<ToolStep>>> tool)
    {
        if (toolRunning || busy) return;
        toolRunning = true;
        foreach (Button button in new[] { DiagnoseButton, FixButton, FixPortsButton, FixConnectionButton, CloseGameButton }) button.IsEnabled = false;
        ToolResultPanel.Visibility = Visibility.Visible;
        ToolResultTitle.Text = $"{name}: checking…";
        ToolResultsList.ItemsSource = null;
        try
        {
            List<ToolStep> steps = await tool();
            ToolResultsList.ItemsSource = steps.Select(step => new StepRow(step.Name, step.Detail,
                step.Ok == true ? "OK" : step.Ok == false ? "PROBLEM" : "NOTE", step.Ok == true ? Success : step.Ok == false ? Danger : Warning)).ToList();
            int problems = steps.Count(step => step.Ok == false);
            ToolResultTitle.Text = problems == 0 ? $"{name}: no problems found" : $"{name}: {problems} problem(s) need attention";
            (Is21 ? (Action<string>)fifa21.Log : fifa20.Log)($"{name}: " + string.Join(" | ", steps.Select(step => $"{step.Name}={(step.Ok == true ? "ok" : step.Ok == false ? "problem" : "note")}")));
        }
        catch (Exception error)
        {
            ToolResultTitle.Text = $"{name} failed: {error.Message}";
        }
        finally
        {
            toolRunning = false;
            foreach (Button button in new[] { DiagnoseButton, FixButton, FixPortsButton, FixConnectionButton, CloseGameButton }) button.IsEnabled = true;
            RefreshLog();
        }
    }

    // ------------------------------------------------------------------ AntiRevival 20 Server database

    private bool fifa20DatabaseBusy;

    private async Task RefreshFifa20DatabaseAsync()
    {
        JsonObject state = await fifa20.GetDatabaseStatusAsync();
        string backend = state["backend"]?.GetValue<string>() ?? "";
        bool postgres = backend == "postgres";
        Fifa20DatabaseStatusText.Text = !state.ContainsKey("backend") ? "Status unavailable: " + (state["error"]?.GetValue<string>() ?? "")
            : postgres ? (state["running"]?.GetValue<bool>() == true ? $"Clubs in the database (running on 127.0.0.1:{state["port"]})." : "Clubs in the database (stopped; hosting starts it).")
            : backend == "sqlite" ? "Clubs in files (moved back). Move to database to use the server database again."
            : backend.StartsWith("sqlite", StringComparison.Ordinal) ? "Clubs in files; the next Host & Play moves them into the database."
            : "FIFA 20 has not been hosted on this PC yet.";
        Fifa20DatabaseStatusText.Foreground = postgres ? Success : Muted;
        bool idle = !fifa20DatabaseBusy && !fifa20.IsHostRunning;
        Fifa20MigrateButton.IsEnabled = idle && backend.StartsWith("sqlite", StringComparison.Ordinal);
        Fifa20RollbackButton.IsEnabled = idle && postgres;
    }

    private async Task Fifa20DatabaseActionAsync(string action, string working)
    {
        if (fifa20DatabaseBusy) return;
        fifa20DatabaseBusy = true;
        Fifa20MigrateButton.IsEnabled = Fifa20RollbackButton.IsEnabled = false;
        Fifa20DatabaseStatusText.Text = working;
        Fifa20DatabaseStatusText.Foreground = Muted;
        try
        {
            string done = await fifa20.RunDatabaseActionAsync(action);
            fifa20DatabaseBusy = false;
            await RefreshFifa20DatabaseAsync();
            Fifa20DatabaseStatusText.Text = done + "  " + Fifa20DatabaseStatusText.Text;
        }
        catch (Exception error) when (error is InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
        {
            fifa20DatabaseBusy = false;
            await RefreshFifa20DatabaseAsync();
            Fifa20DatabaseStatusText.Text = error.Message;
            Fifa20DatabaseStatusText.Foreground = Danger;
        }
        finally
        {
            fifa20DatabaseBusy = false;
            RefreshLog();
        }
    }

    private async void Fifa20MigrateButton_Click(object sender, RoutedEventArgs e) =>
        await Fifa20DatabaseActionAsync("migrate", "Backing up the club files and moving them into the database…");

    private async void Fifa20RollbackButton_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, "Move the FIFA 20 clubs back into club files? Everything played is kept; the database copy is kept too.",
                "AntiRevival 20 Server", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        await Fifa20DatabaseActionAsync("rollback", "Exporting the database into club files and checking them…");
    }

    // ------------------------------------------------------------------ Admin Panel

    private bool adminBusy;

    /// <summary>Shows whether the panel answers and enables the buttons that apply now.</summary>
    private async Task RefreshAdminPanelAsync()
    {
        bool answers = await Fifa21OnlineManager.AdminPanelAnswersAsync();
        string state = fifa21.IsHostRunning
            ? $"Running with your FIFA 21 host at {Fifa21OnlineManager.AdminPanelUrl}"
            : fifa21.IsAdminServerRunning
                ? $"Running (Admin Panel server, this PC only) at {Fifa21OnlineManager.AdminPanelUrl}"
                : answers ? $"Another launcher on this PC serves it at {Fifa21OnlineManager.AdminPanelUrl}" : "Stopped.";
        AdminPanelStatusText.Text = state;
        AdminPanelStatusText.Foreground = answers ? Success : Muted;
        StartAdminPanelButton.IsEnabled = !adminBusy && !answers && !fifa21.IsHostRunning;
        OpenAdminPanelButton.IsEnabled = !adminBusy && answers;
        StopAdminPanelButton.IsEnabled = !adminBusy && fifa21.IsAdminServerRunning;
    }

    private async Task AdminActionAsync(Func<Task<string>> action)
    {
        if (adminBusy) return;
        adminBusy = true;
        await RefreshAdminPanelAsync();
        try
        {
            string done = await action();
            await RefreshAdminPanelAsync();
            if (done.Length > 0) AdminPanelStatusText.Text = done + "  " + AdminPanelStatusText.Text;
        }
        catch (Exception error) when (error is InvalidOperationException or IOException or System.ComponentModel.Win32Exception or TaskCanceledException)
        {
            adminBusy = false;
            await RefreshAdminPanelAsync();
            AdminPanelStatusText.Text = error.Message;
            AdminPanelStatusText.Foreground = Danger;
        }
        finally
        {
            adminBusy = false;
            await RefreshAdminPanelAsync();
            RefreshLog();
        }
    }

    private async void StartAdminPanelButton_Click(object sender, RoutedEventArgs e) => await AdminActionAsync(async () =>
    {
        if (Fifa20Active || fifa21.IsGuestConnected) throw new InvalidOperationException("Stop the running session first, then start the Admin Panel.");
        AdminPanelStatusText.Text = "Starting the Admin Panel server and the club database… (up to a minute)";
        await fifa21.StartAdminServerAsync();
        OpenAdminPanel();
        return "Admin Panel started.";
    });

    private async void OpenAdminPanelButton_Click(object sender, RoutedEventArgs e) => await AdminActionAsync(async () =>
    {
        if (!await Fifa21OnlineManager.AdminPanelAnswersAsync()) throw new InvalidOperationException("The Admin Panel is not running. Press Start admin panel (or host FIFA 21) first.");
        OpenAdminPanel();
        return "";
    });

    private async void StopAdminPanelButton_Click(object sender, RoutedEventArgs e) => await AdminActionAsync(async () =>
    {
        await fifa21.StopAdminServerAsync();
        return "Admin Panel stopped.";
    });

    private static void OpenAdminPanel() =>
        Process.Start(new ProcessStartInfo(Fifa21OnlineManager.AdminPanelUrl) { UseShellExecute = true });

    // ------------------------------------------------------------------ updates

    private Version? InstalledVersion() => RuntimeStore.ReadVersion(runtimeRootPath)?.Version;

    private void ShowInstalledVersion() =>
        UpdateVersionText.Text = $"Installed version: {InstalledVersion()?.ToString() ?? "unknown"}";

    /// <summary>The version an updater exe installs (its product version), or null when the file is not an Anti Revival updater.</summary>
    private static Version? UpdaterVersion(string path)
    {
        try
        {
            FileVersionInfo info = FileVersionInfo.GetVersionInfo(path);
            if (info.ProductName != "Anti Revival Updater") return null;
            return Version.TryParse((info.ProductVersion ?? "").Split('+')[0], out Version? version) ? version : null;
        }
        catch (Exception error) when (error is FileNotFoundException or IOException) { return null; }
    }

    private void CheckUpdatesButton_Click(object sender, RoutedEventArgs e)
    {
        ShowInstalledVersion();
        var folders = new List<string>();
        if (RuntimeStore.ReadLauncherLocation().Path is { } exe && Path.GetDirectoryName(exe) is { } exeFolder) folders.Add(exeFolder);
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        folders.Add(Path.Combine(profile, "Downloads"));
        folders.Add(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        folders = folders.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var found = folders.SelectMany(folder => SafeFiles(folder, "*Updater*.exe"))
            .Select(path => (Path: path, Version: UpdaterVersion(path))).Where(item => item.Version is not null).ToList();
        ShowUpdateChoice(found, $"Searched: {string.Join(", ", folders)}.");
    }

    private static IEnumerable<string> SafeFiles(string folder, string pattern)
    {
        try { return Directory.EnumerateFiles(folder, pattern, SearchOption.TopDirectoryOnly).ToList(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return []; }
    }

    private void BrowseUpdaterButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "Choose the Anti Revival Updater file", Filter = "Anti Revival Updater (*.exe)|*.exe" };
        if (dialog.ShowDialog(this) != true) return;
        Version? version = UpdaterVersion(dialog.FileName);
        if (version is null)
        {
            UpdateStatusText.Text = "That file is not an Anti Revival Updater.";
            InstallUpdateButton.Visibility = Visibility.Collapsed;
            return;
        }
        ShowUpdateChoice([(dialog.FileName, version)], "");
    }

    private void ShowUpdateChoice(List<(string Path, Version? Version)> found, string searched)
    {
        Version installed = InstalledVersion() ?? new Version(0, 0);
        var newest = found.Where(item => item.Version > installed).OrderByDescending(item => item.Version).FirstOrDefault();
        if (newest.Path is null)
        {
            updaterPath = null;
            InstallUpdateButton.Visibility = Visibility.Collapsed;
            string newestSeen = found.Count == 0 ? "No updater file was found." : $"The newest updater found is {found.Max(item => item.Version)}, which is not newer.";
            UpdateStatusText.Text = $"You have the latest version available on this PC ({installed}). {newestSeen} {searched} " +
                                    "When a new update is released, download its \"Anti Revival Updater\" file and press Check for Updates again.";
            return;
        }
        updaterPath = newest.Path;
        InstallUpdateButton.Content = $"INSTALL UPDATE {newest.Version}";
        InstallUpdateButton.Visibility = Visibility.Visible;
        UpdateStatusText.Text = $"Update {newest.Version} is ready: {newest.Path}. Installing closes the launcher, adds only the changed files, " +
                                "verifies every file and keeps your clubs, accounts and settings.";
    }

    private void InstallUpdateButton_Click(object sender, RoutedEventArgs e)
    {
        if (updaterPath is null || !File.Exists(updaterPath)) { UpdateStatusText.Text = "The updater file is gone. Press Check for Updates again."; return; }
        if (Fifa20Active || Fifa21Active || busy)
        {
            UpdateStatusText.Text = "Stop the running session first (Play page → Stop & Restore), then install the update.";
            return;
        }
        if (!Confirm("Install the update now?\n\nThe launcher closes, the updater installs the update and verifies it, then you can start the launcher again from the updater window."))
            return;
        try
        {
            Process.Start(new ProcessStartInfo(updaterPath, $"--wait-pid {Environment.ProcessId}") { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(updaterPath)! });
            fifa20.Log($"Started the updater {updaterPath}; closing the launcher for the update.");
            Application.Current.Shutdown();
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or IOException)
        {
            UpdateStatusText.Text = $"Could not start the updater: {error.Message}";
        }
    }
}

/// <summary>Tolerant readers for the Overview document (a missing or mistyped value reads as empty / 0).</summary>
internal static class OverviewJson
{
    public static string Str(this JsonObject node, string key) =>
        node[key] is JsonValue value && value.TryGetValue(out string? text) ? text ?? "" : "";

    public static long Int(this JsonObject node, string key) =>
        node[key] is JsonValue value ? value.TryGetValue(out long number) ? number : value.TryGetValue(out double real) ? (long)real : 0 : 0;

    public static JsonObject? Obj(this JsonObject node, string key) => node[key] as JsonObject;
}
