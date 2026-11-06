using System.Globalization;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;

namespace AntiRevival.Tools.Pages;

/// <summary>
/// Anti Grind tournaments (the hub, services/hub): create, configure and publish; approve or reject applications; the random
/// draw; fixtures, opponents, times, results and corrections; eliminations and the winner; the audit log. Every change goes
/// through the hub's admin API over SSH (Remote.HubAsync). Times are typed and shown in this PC's time zone; the hub stores UTC.
/// </summary>
public sealed class TournamentsPage : UserControl
{
    private readonly StackPanel _list = new();
    private readonly StackPanel _detail = new();
    private readonly TextBlock _status = new() { FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
    private long? _selected;
    private JsonObject? _current;

    private static readonly (string Key, string Label)[] Formats =
        [("knockout1", "Knockout, one match"), ("knockout2", "Knockout, two legs"), ("groups_knockout", "Groups, then knockout"), ("league", "League")];
    private static readonly (string Key, string Label)[] Kinds = [("friendly_competition", "Friendly Competition"), ("online_friendlies", "Online Friendlies")];
    private static readonly (string Key, string Label)[] Games = [("fifa21", "FIFA 21"), ("fifa20", "FIFA 20")];

    public TournamentsPage()
    {
        Foreground = Ui.Brush("PrimaryText");
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition());
        var head = new Grid();
        var titles = new StackPanel();
        titles.Children.Add(new TextBlock { Text = "Tournaments", Style = (Style)FindResource("PageTitleStyle") });
        titles.Children.Add(new TextBlock { Text = "Anti Grind tournaments in the launcher. Times are your time; players see theirs. A match not played within its window is forfeited by the hub.", Style = (Style)FindResource("PageSubtitleStyle") });
        head.Children.Add(titles);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top };
        buttons.Children.Add(Btn("New tournament", (_, _) => _ = CreateAsync(), primary: true, width: 150));
        buttons.Children.Add(Btn("Audit log", (_, _) => _ = AuditAsync(), width: 110));
        buttons.Children.Add(Btn("Refresh", (_, _) => _ = LoadAsync(), width: 100));
        head.Children.Add(buttons);
        root.Children.Add(head);
        var body = new Grid { Margin = new Thickness(0, 8, 0, 0) };
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(250) });
        body.ColumnDefinitions.Add(new ColumnDefinition());
        var left = new DockPanel { Margin = new Thickness(0, 0, 14, 0) };
        DockPanel.SetDock(_status, Dock.Bottom);
        left.Children.Add(_status);
        left.Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _list });
        body.Children.Add(left);
        var right = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _detail };
        Grid.SetColumn(right, 1);
        body.Children.Add(right);
        Grid.SetRow(body, 1);
        root.Children.Add(body);
        Content = root;
        Loaded += (_, _) => _ = LoadAsync();
    }

    // ---- list
    private async Task LoadAsync()
    {
        _status.Text = "Reading from the hub…";
        _status.Foreground = Ui.Brush("SecondaryText");
        try
        {
            var data = await Remote.HubAsync("GET", "/admin/tournaments");
            var list = data["tournaments"]!.AsArray().OfType<JsonObject>().ToList();
            _list.Children.Clear();
            foreach (var t in list)
            {
                long id = t.L("id");
                var item = new StackPanel();
                item.Children.Add(new TextBlock { Text = t.S("name"), FontWeight = FontWeights.Bold, FontSize = 13.5, TextTrimming = TextTrimming.CharacterEllipsis });
                int pending = t["applications"]?.AsArray().Count(a => a.S("status") == "pending") ?? 0;
                item.Children.Add(new TextBlock { Text = $"{Label(Games, t.S("game"))} · {t.S("status")}{(t["published"]?.GetValue<bool>() == true ? "" : " · hidden")} · {t.L("teamCount")} teams" + (pending > 0 ? $" · {pending} to review" : ""),
                                                  FontSize = 11, Foreground = pending > 0 ? Ui.Brush("WarningBrush") : Ui.Brush("SecondaryText") });
                var card = new Border
                {
                    Child = item, Padding = new Thickness(12, 10, 12, 10), Margin = new Thickness(0, 0, 0, 8), CornerRadius = new CornerRadius(10), Cursor = System.Windows.Input.Cursors.Hand,
                    Background = Ui.Brush(id == _selected ? "PanelRaised" : "PanelBackground"), BorderThickness = new Thickness(1),
                    BorderBrush = id == _selected ? Ui.Brush("Accent") : Ui.Brush("SubtleBorder"),
                };
                card.MouseLeftButtonUp += (_, _) => { _selected = id; _ = LoadAsync(); };
                _list.Children.Add(card);
            }
            if (list.Count == 0) _list.Children.Add(Muted("No tournament yet. Press New tournament."));
            _selected ??= list.FirstOrDefault()?.L("id");
            _current = list.FirstOrDefault(t => t.L("id") == _selected);
            RenderDetail();
            _status.Text = $"Updated {DateTime.Now:T}.";
        }
        catch (Exception error)
        {
            _status.Text = "The hub did not answer: " + error.Message;
            _status.Foreground = Ui.Brush("DangerBrush");
        }
    }

    private async Task CreateAsync()
    {
        var name = Ui.Ask("New tournament", "Its name (3-60 characters). Everything else is set on the next screen; it stays hidden until you open applications.", "Anti Grind Cup", "Create");
        if (string.IsNullOrWhiteSpace(name)) return;
        await Act(async () =>
        {
            var t = await Remote.HubAsync("POST", "/admin/tournaments", new JsonObject { ["name"] = name, ["game"] = "fifa21", ["format"] = "knockout1", ["kind"] = "friendly_competition", ["house_rule"] = "CLASSIC" });
            _selected = t.L("id");
        });
    }

    private async Task AuditAsync()
    {
        try
        {
            var data = await Remote.HubAsync("GET", "/admin/audit?limit=60");
            var lines = data["audit"]!.AsArray().OfType<JsonObject>().Select(a =>
                $"{DateTimeOffset.FromUnixTimeSeconds(a.L("at")).ToLocalTime():d MMM HH:mm}  {a.S("actor")}  {a.S("action")}  {a.S("detail")}");
            Ui.Info(string.Join("\n", lines), "Hub audit log (newest first)");
        }
        catch (Exception error) { Ui.Error(error.Message); }
    }

    // ---- detail
    private void RenderDetail()
    {
        _detail.Children.Clear();
        if (_current is not { } t) return;
        long id = t.L("id");
        string status = t.S("status");
        bool drawn = status is "running" or "finished";

        // Settings
        var settings = new Grid();
        settings.ColumnDefinitions.Add(new ColumnDefinition());
        settings.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
        settings.ColumnDefinitions.Add(new ColumnDefinition());
        var a = new StackPanel();
        var b = new StackPanel();
        var name = Field(a, "NAME", t.S("name"));
        var game = Choice(a, "GAME", Games, t.S("game"), !drawn);
        var kind = Choice(a, "TYPE", Kinds, t.S("kind"), true);
        var houseRule = Field(a, "HOUSE RULE (game type the two players choose in Online Friendlies)", t.S("houseRule"));
        var format = Choice(a, "FORMAT", Formats, t.S("format"), !drawn);
        var groups = Field(b, "GROUPS (groups then knockout)", t.L("groupCount").ToString(CultureInfo.InvariantCulture));
        var advance = Field(b, "QUALIFIERS PER GROUP", t.L("advance").ToString(CultureInfo.InvariantCulture));
        var legs = Field(b, "LEGS (league: 1 or 2)", t.L("legs").ToString(CultureInfo.InvariantCulture));
        var maxTeams = Field(b, "MAX TEAMS", t.L("maxTeams").ToString(CultureInfo.InvariantCulture));
        var starts = Field(b, "FIRST ROUND (yyyy-MM-dd HH:mm, your time; empty: schedule by hand)", LocalText(t.L("startsAt")));
        var closes = Field(b, "APPLICATIONS CLOSE (yyyy-MM-dd HH:mm, optional)", LocalText(t.L("registrationClosesAt")));
        var roundDays = Field(b, "DAYS BETWEEN ROUNDS", t.L("roundDays").ToString(CultureInfo.InvariantCulture));
        var window = Field(b, "MATCH WINDOW, MINUTES (then forfeit)", t.L("matchWindowMinutes").ToString(CultureInfo.InvariantCulture));
        var prize = Field(a, "PRIZE", t.S("prize"));
        var rules = Field(a, "RULES (players read these in the launcher)", t.S("rules"), multiline: true);
        if (drawn) { groups.IsEnabled = advance.IsEnabled = legs.IsEnabled = false; }
        settings.Children.Add(a);
        Grid.SetColumn(b, 2);
        settings.Children.Add(b);
        var settingsPanel = new StackPanel();
        settingsPanel.Children.Add(Section($"{t.S("name")}  ·  {status}{(t["published"]?.GetValue<bool>() == true ? " · published" : " · hidden")}"));
        settingsPanel.Children.Add(settings);
        var actions = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
        actions.Children.Add(Btn("Save settings", (_, _) => _ = Act(() => Remote.HubAsync("PATCH", $"/admin/tournaments/{id}", Clean(new JsonObject
        {
            ["name"] = name.Text.Trim(), ["game"] = drawn ? null : Key(game), ["kind"] = Key(kind), ["house_rule"] = houseRule.Text.Trim(),
            ["format"] = drawn ? null : Key(format), ["group_count"] = drawn ? null : Num(groups), ["advance"] = drawn ? null : Num(advance),
            ["legs"] = drawn ? null : Num(legs), ["max_teams"] = Num(maxTeams), ["starts_at"] = Epoch(starts.Text), ["registration_closes_at"] = Epoch(closes.Text),
            ["round_days"] = Num(roundDays), ["match_window_minutes"] = Num(window), ["prize"] = prize.Text.Trim(), ["rules"] = rules.Text.Trim(),
        }))), primary: true, width: 130));
        if (status == "draft") actions.Children.Add(Btn("Open applications", (_, _) => _ = Status(id, "registration"), width: 150));
        if (status == "registration") actions.Children.Add(Btn("Back to draft", (_, _) => _ = Status(id, "draft"), width: 120));
        if (status is "draft" or "registration")
            actions.Children.Add(Btn("Make the draw", (_, _) =>
            {
                if (Ui.Confirm("Make the draw", $"Randomly draw every fixture from the {t.L("teamCount")} approved teams and start the tournament? Applications close.", "Draw"))
                    _ = Act(() => Remote.HubAsync("POST", $"/admin/tournaments/{id}/draw"));
            }, primary: true, width: 130));
        if (status == "running") actions.Children.Add(Btn("Finish", (_, _) => _ = Status(id, "finished"), width: 90));
        if (status == "finished") actions.Children.Add(Btn("Reopen", (_, _) => _ = Status(id, "running"), width: 90));
        if (status != "cancelled") actions.Children.Add(Btn("Cancel tournament", (_, _) => { if (Ui.Confirm("Cancel", "Cancel this tournament? Players see it as cancelled.", "Cancel it", danger: true)) _ = Status(id, "cancelled"); }, width: 150, danger: true));
        if (status == "cancelled") actions.Children.Add(Btn("Back to draft", (_, _) => _ = Status(id, "draft"), width: 120));
        bool published = t["published"]?.GetValue<bool>() == true;
        actions.Children.Add(Btn(published ? "Hide from launcher" : "Publish", (_, _) => _ = Act(() => Remote.HubAsync("POST", $"/admin/tournaments/{id}/publish", new JsonObject { ["published"] = !published })), width: 150));
        settingsPanel.Children.Add(actions);
        _detail.Children.Add(Card(settingsPanel));

        // Applications
        var apps = t["applications"]?.AsArray().OfType<JsonObject>().ToList() ?? [];
        var appPanel = new StackPanel();
        appPanel.Children.Add(Section($"Applications ({apps.Count(x => x.S("status") == "approved")} approved of {apps.Count})"));
        foreach (var app in apps)
        {
            long aid = app.L("id");
            var row = Row(new GridLength(1.4, GridUnitType.Star), new GridLength(1, GridUnitType.Star), new GridLength(0.8, GridUnitType.Star), GridLength.Auto);
            Put(row, 0, Ui.Text($"{app.S("teamName")}  (@{app.S("username")})"));
            Put(row, 1, Ui.Text($"account {app.S("account")}" + (app["eliminated"]?.GetValue<bool>() == true ? " · eliminated" : ""), "MutedCellStyle"));
            Put(row, 2, Ui.Text(app.S("status"), app.S("status") == "approved" ? "CellStyle" : "MutedCellStyle"));
            var act = new StackPanel { Orientation = Orientation.Horizontal };
            if (!drawn)
            {
                if (app.S("status") != "approved") act.Children.Add(Small("Approve", (_, _) => _ = Decide(aid, "approved")));
                if (app.S("status") != "rejected") act.Children.Add(Small("Reject", (_, _) => _ = Decide(aid, "rejected", ask: true), danger: true));
            }
            else if (app.S("status") == "approved")
            {
                bool out_ = app["eliminated"]?.GetValue<bool>() == true;
                act.Children.Add(Small(out_ ? "Qualify" : "Eliminate", (_, _) => _ = Act(() => Remote.HubAsync("POST", $"/admin/applications/{aid}/eliminated", new JsonObject { ["eliminated"] = !out_ }))));
                act.Children.Add(Small("Winner", (_, _) => { if (Ui.Confirm("Winner", $"Make {app.S("teamName")} the winner and finish the tournament?", "Yes")) _ = Act(() => Remote.HubAsync("POST", $"/admin/tournaments/{id}/winner", new JsonObject { ["team"] = aid })); }));
                act.Children.Add(Small("Replace player", (_, _) =>
                {
                    var discord = Ui.Ask("Replace player", "Discord id of the player who takes this team's place (Discord & players lists them).", "", "Replace");
                    if (!string.IsNullOrWhiteSpace(discord)) _ = Act(() => Remote.HubAsync("POST", $"/admin/applications/{aid}/replace", new JsonObject { ["discordId"] = discord }));
                }));
            }
            Put(row, 3, act);
            appPanel.Children.Add(new Border { Style = (Style)FindResource("RowStyle"), Child = row });
        }
        if (apps.Count == 0) appPanel.Children.Add(Muted(status == "registration" ? "No application yet." : "Open applications so players can apply in the launcher."));
        _detail.Children.Add(Card(appPanel));

        // Fixtures
        var fixtures = t["fixtures"]?.AsArray().OfType<JsonObject>().ToList() ?? [];
        if (fixtures.Count > 0)
        {
            var teams = apps.Where(x => x.S("status") == "approved").Select(x => (x.L("id"), x.S("teamName"))).ToList();
            var fxPanel = new StackPanel();
            fxPanel.Children.Add(Section("Fixtures"));
            fxPanel.Children.Add(Muted("Set a time, enter or correct a result (a level knockout needs a winner: penalties), change the opponents, void or reopen. Results from the game servers arrive by themselves; your entry always wins over them."));
            string last = "";
            foreach (var f in fixtures)
            {
                string group = f.S("stage") == "knockout" ? f.S("label") : f.S("label").Split(',')[0];
                if (group != last) { fxPanel.Children.Add(new TextBlock { Text = group, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 12, 0, 2) }); last = group; }
                fxPanel.Children.Add(FixtureEditor(f, teams));
            }
            _detail.Children.Add(Card(fxPanel));
        }
        if (t["standings"] is JsonObject standings)
            foreach (var (groupName, rows) in standings)
            {
                var p = new StackPanel();
                p.Children.Add(Section(groupName));
                foreach (var r in rows!.AsArray().OfType<JsonObject>())
                    p.Children.Add(Ui.Text($"{r.L("position")}. {r["team"]?.S("teamName")}   P{r.L("played")}  W{r.L("won")}  D{r.L("drawn")}  L{r.L("lost")}  GD {r.L("gd")}  {r.L("points")} pts"));
                _detail.Children.Add(Card(p));
            }
    }

    private UIElement FixtureEditor(JsonObject f, List<(long Id, string Name)> teams)
    {
        long fid = f.L("id");
        var panel = new StackPanel { Margin = new Thickness(0, 4, 0, 8) };
        var line = new WrapPanel();
        var options = new List<(string Key, string Label)> { ("", "TBD") };
        options.AddRange(teams.Select(t => (t.Id.ToString(CultureInfo.InvariantCulture), t.Name)));
        var home = Combo(options.ToArray(), f["home"]?.S("id") ?? "", 150);
        var away = Combo(options.ToArray(), f["away"]?.S("id") ?? "", 150);
        var hg = Box(f["homeGoals"]?.ToString() ?? "", 40);
        var ag = Box(f["awayGoals"]?.ToString() ?? "", 40);
        var winnerOptions = new List<(string, string)> { ("", "winner: by score") };
        foreach (var side in new[] { f["home"], f["away"] }.OfType<JsonObject>()) winnerOptions.Add((side.S("id"), "winner: " + side.S("teamName")));
        var winner = Combo(winnerOptions.ToArray(), f["winner"]?.ToString() ?? "", 170);
        var when = Box(LocalText(f.L("scheduledAt")), 130);
        line.Children.Add(home);
        line.Children.Add(hg);
        line.Children.Add(new TextBlock { Text = "–", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 4, 0) });
        line.Children.Add(ag);
        line.Children.Add(away);
        line.Children.Add(winner);
        panel.Children.Add(line);
        var info = $"{f.S("status")}" + (f.S("decidedBy").Length > 0 ? $" ({f.S("decidedBy")})" : "") + (f["checkedIn"]?["home"]?.GetValue<bool>() == true ? " · home checked in" : "")
                   + (f["checkedIn"]?["away"]?.GetValue<bool>() == true ? " · away checked in" : "") + (f.S("note").Length > 0 ? " · " + f.S("note") : "");
        var buttons = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
        buttons.Children.Add(when);
        buttons.Children.Add(Small("Set time", (_, _) =>
        {
            if (Epoch(when.Text) is not long at) { Ui.Error("Type the time as yyyy-MM-dd HH:mm (your time)."); return; }
            _ = Act(() => Remote.HubAsync("POST", $"/admin/fixtures/{fid}/schedule", new JsonObject { ["at"] = at }));
        }));
        buttons.Children.Add(Small("Save result", (_, _) =>
        {
            if (!int.TryParse(hg.Text, out int h) || !int.TryParse(ag.Text, out int a)) { Ui.Error("Type both scores."); return; }
            _ = Act(() => Remote.HubAsync("POST", $"/admin/fixtures/{fid}/result", new JsonObject
            {
                ["homeGoals"] = h, ["awayGoals"] = a, ["winner"] = Key(winner) is { Length: > 0 } w ? long.Parse(w, CultureInfo.InvariantCulture) : null, ["revision"] = f.L("revision"),
            }));
        }));
        buttons.Children.Add(Small("Save opponents", (_, _) => _ = Act(() => Remote.HubAsync("POST", $"/admin/fixtures/{fid}", new JsonObject { ["home"] = Key(home), ["away"] = Key(away) }))));
        buttons.Children.Add(Small("Reopen", (_, _) => _ = Act(() => Remote.HubAsync("POST", $"/admin/fixtures/{fid}", new JsonObject { ["status"] = f.L("scheduledAt") > 0 ? "scheduled" : "pending", ["lock"] = false }))));
        buttons.Children.Add(Small("Void", (_, _) => { if (Ui.Confirm("Void match", "Void this match? Nobody wins it.", "Void", danger: true)) _ = Act(() => Remote.HubAsync("POST", $"/admin/fixtures/{fid}", new JsonObject { ["status"] = "void" })); }, danger: true));
        buttons.Children.Add(Small("Note", (_, _) => { var note = Ui.Ask("Note", "Shown to the players with this match.", f.S("note")); if (note is not null) _ = Act(() => Remote.HubAsync("POST", $"/admin/fixtures/{fid}", new JsonObject { ["note"] = note, ["lock"] = f["decidedBy"] is not null })); }));
        panel.Children.Add(buttons);
        panel.Children.Add(new TextBlock { Text = info, FontSize = 11, Foreground = Ui.Brush("SecondaryText"), Margin = new Thickness(2, 2, 0, 0), TextWrapping = TextWrapping.Wrap });
        return new Border { Style = (Style)FindResource("RowStyle"), Child = panel };
    }

    // ---- actions
    private Task Status(long id, string status) => Act(() => Remote.HubAsync("POST", $"/admin/tournaments/{id}/status", new JsonObject { ["status"] = status }));

    private Task Decide(long appId, string status, bool ask = false)
    {
        string? note = ask ? Ui.Ask("Reason", "Optional: why (the player sees it).", "") : "";
        if (note is null) return Task.CompletedTask;
        return Act(() => Remote.HubAsync("POST", $"/admin/applications/{appId}", new JsonObject { ["status"] = status, ["note"] = note }));
    }

    private async Task Act(Func<Task> work)
    {
        try { await work(); }
        catch (Exception error) { Ui.Error(error.Message, "The hub refused"); }
        await LoadAsync();
    }

    private Task Act(Func<Task<JsonObject>> work) => Act(async () => { await work(); });

    // ---- helpers
    private static JsonObject Clean(JsonObject o)
    {
        foreach (var key in o.Where(kv => kv.Value is null).Select(kv => kv.Key).ToList()) o.Remove(key);
        return o;
    }

    private static string LocalText(long epoch) => epoch > 0 ? DateTimeOffset.FromUnixTimeSeconds(epoch).ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) : "";

    private static long? Epoch(string text) =>
        DateTime.TryParseExact(text.Trim(), "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var local)
            ? new DateTimeOffset(local).ToUnixTimeSeconds() : null;

    private static long? Num(TextBox box) => long.TryParse(box.Text.Trim(), out var n) ? n : null;
    private static string Key(ComboBox box) => (box.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
    private static string Label((string Key, string Label)[] options, string key) => options.FirstOrDefault(o => o.Key == key).Label ?? key;

    private TextBox Field(Panel parent, string label, string value, bool multiline = false)
    {
        parent.Children.Add(new TextBlock { Text = label, Style = (Style)FindResource("FieldLabelStyle"), Margin = new Thickness(0, 8, 0, 4), TextWrapping = TextWrapping.Wrap });
        var box = new TextBox { Text = value, Style = (Style)FindResource("FieldTextBoxStyle") };
        if (multiline) { box.AcceptsReturn = true; box.TextWrapping = TextWrapping.Wrap; box.MinHeight = 90; box.VerticalContentAlignment = VerticalAlignment.Top; }
        parent.Children.Add(box);
        return box;
    }

    private ComboBox Choice(Panel parent, string label, (string Key, string Label)[] options, string value, bool enabled)
    {
        parent.Children.Add(new TextBlock { Text = label, Style = (Style)FindResource("FieldLabelStyle"), Margin = new Thickness(0, 8, 0, 4) });
        var box = Combo(options, value, double.NaN);
        box.IsEnabled = enabled;
        parent.Children.Add(box);
        return box;
    }

    private ComboBox Combo((string Key, string Label)[] options, string value, double width)
    {
        var box = new ComboBox { Style = (Style)FindResource("DarkComboBoxStyle"), Height = 36, Width = width, Margin = new Thickness(0, 0, 6, 0) };
        foreach (var (key, label) in options) box.Items.Add(new ComboBoxItem { Content = label, Tag = key, IsSelected = key == value });
        if (box.SelectedIndex < 0) box.SelectedIndex = 0;
        return box;
    }

    private TextBox Box(string text, double width) => new() { Text = text, Width = width, Style = (Style)FindResource("FieldTextBoxStyle"), Margin = new Thickness(0, 0, 6, 0) };

    private Button Btn(string text, RoutedEventHandler click, bool primary = false, double width = double.NaN, bool danger = false)
    {
        var b = new Button { Content = text, Height = 38, Width = width, Margin = new Thickness(8, 0, 0, 6), Style = (Style)FindResource(danger ? "DangerButtonStyle" : primary ? "ActionButtonStyle" : "SettingsButtonStyle") };
        b.Click += click;
        return b;
    }

    private Button Small(string text, RoutedEventHandler click, bool danger = false)
    {
        var b = new Button { Content = text, Margin = new Thickness(0, 0, 6, 0), Style = (Style)FindResource(danger ? "SmallDangerButtonStyle" : "SmallButtonStyle") };
        b.Click += click;
        return b;
    }

    private Border Card(UIElement child) => new() { Style = (Style)FindResource("CardBorderStyle"), Padding = new Thickness(18, 14, 18, 14), Margin = new Thickness(0, 0, 0, 12), Child = child };
    private TextBlock Section(string text) => new() { Text = text, Style = (Style)FindResource("SectionTitleStyle"), Margin = new Thickness(0, 0, 0, 6) };
    private static TextBlock Muted(string text) => new() { Text = text, FontSize = 11.5, Foreground = Ui.Brush("SecondaryText"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 4) };

    private static Grid Row(params GridLength[] widths)
    {
        var g = new Grid();
        foreach (var w in widths) g.ColumnDefinitions.Add(new ColumnDefinition { Width = w });
        return g;
    }

    private static void Put(Grid grid, int column, UIElement element)
    {
        Grid.SetColumn(element, column);
        grid.Children.Add(element);
    }
}
