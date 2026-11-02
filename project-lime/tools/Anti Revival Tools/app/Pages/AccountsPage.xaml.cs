using System.IO;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace AntiRevival.Tools.Pages;

/// <summary>Accounts of one game, from antirevival-accounts on the VPS (deploy/linux/antirevival-accounts.py).</summary>
public partial class AccountsPage : UserControl
{
    private readonly string _game;
    private JsonObject? _data;
    private bool _working;
    private static readonly Regex AccountName = new("^[A-Za-z0-9_.-]{3,16}$");

    private (string Header, GridLength Width)[] Columns => _game == "21"
        ? [("ACCOUNT", new(1.4, GridUnitType.Star)), ("TYPE", new(96)), ("LAST PLAYED", new(1.7, GridUnitType.Star)), ("FROM", new(1, GridUnitType.Star)),
           ("SESSIONS", new(70)), ("COINS", new(1, GridUnitType.Star)), ("CLUB MADE", new(1.1, GridUnitType.Star)), ("", new(196))]
        : [("ACCOUNT", new(1.4, GridUnitType.Star)), ("PERSONA", new(1.2, GridUnitType.Star)), ("STATUS", new(90)), ("LAST SIGN-IN", new(1.7, GridUnitType.Star)),
           ("SESSIONS", new(70)), ("CREATED", new(1.2, GridUnitType.Star)), ("", new(196))];

    public AccountsPage(string game)
    {
        InitializeComponent();
        _game = game;
        Title.Text = $"FIFA {game} accounts";
        Subtitle.Text = game == "21"
            ? "Every club on the Anti Revival server, from every device: the account it belongs to, when and from where it last played. Rename moves the club (coins, players, squads) to the new name; Delete detaches it (kept, and restorable)."
            : "Every FIFA 20 account on the Anti Revival server, with its last sign-in. Rename changes the user and persona name; Disable signs the account out and stops it signing in (Enable undoes it).";
        ShowDevices.Visibility = ShowDeleted.Visibility = game == "21" ? Visibility.Visible : Visibility.Collapsed;
        HeaderRow.Child = Row(Columns.Select(c => (UIElement)Ui.Text(c.Header, "HeaderCellStyle")).ToArray());
        Loaded += async (_, _) => { if (_data == null) await LoadAsync(); };
    }

    private Grid Row(UIElement[] cells)
    {
        var grid = new Grid();
        for (var i = 0; i < Columns.Length; i++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = Columns[i].Width });
            if (i < cells.Length)
            {
                Grid.SetColumn(cells[i], i);
                if (cells[i] is FrameworkElement f) f.Margin = new Thickness(0, 0, 10, 0);
                grid.Children.Add(cells[i]);
            }
        }
        return grid;
    }

    private async Task LoadAsync()
    {
        StatusText.Text = "Reading the accounts from the server…";
        RefreshButton.IsEnabled = false;
        try
        {
            _data = await Remote.AccountsAsync("list");
            Show();
            StatusText.Text = $"Read {DateTime.Now:HH:mm:ss}. Passwords are never shown: player accounts have none, and the Admin Panel's is stored only as a hash.";
        }
        catch (Exception error)
        {
            StatusText.Text = "Could not read the accounts: " + error.Message;
            StatusText.Foreground = Ui.Brush("DangerBrush");
        }
        finally { RefreshButton.IsEnabled = true; }
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => _ = LoadAsync();
    private void Filter_Changed(object sender, RoutedEventArgs e) => Show();

    private void Show()
    {
        if (_data == null || Rows == null) return;
        Rows.Children.Clear();
        var q = Search.Text.Trim().ToLowerInvariant();
        var launcherNames = _data["launcherAccounts"]!.AsArray().Select(n => n!.ToString()).ToList();
        ShowLauncherNames(launcherNames);
        if (_game == "21")
        {
            var all = _data["fifa21"]!.AsArray().Select(r => r!.AsObject()).ToList();
            var named = all.Where(r => r.S("kind") == "account").ToList();
            var active = all.Count(r => DateTimeOffset.TryParse(r.S("lastSeen"), out var t) && DateTimeOffset.Now - t < TimeSpan.FromDays(7));
            SetStats(("Accounts", named.Count.ToString()), ("Clubs", all.Count(r => r.S("kind") != "deleted").ToString()), ("Played this week", active.ToString()));
            foreach (var r in all.OrderByDescending(r => r.S("lastSeen")))
            {
                var kind = r.S("kind");
                if (kind == "device" && ShowDevices.IsChecked != true || kind == "deleted" && ShowDeleted.IsChecked != true) continue;
                var name = r.S("account");
                if (q.Length > 0 && !$"{name} {r.S("display")} {r.S("lastAddress")} {r.S("club")}".ToLowerInvariant().Contains(q)) continue;
                var title = kind == "account" ? name : kind == "deleted" ? r.S("display").Replace("~deleted~", "").Trim() : r.S("display");
                Rows.Children.Add(new Border
                {
                    Style = (Style)FindResource("RowStyle"),
                    Child = Row([
                        Ui.Text(string.IsNullOrEmpty(title) ? $"Club {r.S("club")}" : title),
                        Badge(kind == "account" ? "Account" : kind == "deleted" ? "Deleted" : "No name", kind),
                        Ui.Text(Json.When(r.S("lastSeen")), "MutedCellStyle"),
                        Ui.Text(r.S("lastAddress", "–"), "MutedCellStyle"),
                        Ui.Text(r.S("sessions"), "MutedCellStyle"),
                        Ui.Text(r.L("coins").ToString("N0"), "MutedCellStyle"),
                        Ui.Text(Json.When(r.S("created")).Split("  ·")[0], "MutedCellStyle"),
                        Actions21(r, kind, name),
                    ]),
                });
            }
        }
        else
        {
            var all = _data["fifa20"]!.AsArray().Select(r => r!.AsObject()).ToList();
            SetStats(("Accounts", all.Count.ToString()), ("Enabled", all.Count(r => r["enabled"]?.GetValue<bool>() == true).ToString()),
                     ("Signed in this week", all.Count(r => DateTimeOffset.TryParse(r.S("last"), out var t) && DateTimeOffset.Now - t < TimeSpan.FromDays(7)).ToString()));
            foreach (var r in all.OrderByDescending(r => r.S("last")))
            {
                if (q.Length > 0 && !$"{r.S("username")} {r.S("display_name")}".ToLowerInvariant().Contains(q)) continue;
                var enabled = r["enabled"]?.GetValue<bool>() == true;
                var system = r.S("account_id") == "anti-revival-host-local";   // the FIFA 20 server's own account
                Rows.Children.Add(new Border
                {
                    Style = (Style)FindResource("RowStyle"),
                    Child = Row([
                        Ui.Text(r.S("username")),
                        Ui.Text(r.S("display_name", "–"), "MutedCellStyle"),
                        Badge(system ? "Server" : enabled ? "Enabled" : "Disabled", system ? "device" : enabled ? "account" : "deleted"),
                        Ui.Text(Json.When(r.S("last")), "MutedCellStyle"),
                        Ui.Text(r.S("sessions"), "MutedCellStyle"),
                        Ui.Text(Json.When(r.S("created_at")).Split("  ·")[0], "MutedCellStyle"),
                        system ? Ui.Text("The server's own account", "MutedCellStyle") : Actions20(r, enabled),
                    ]),
                });
            }
        }
        if (Rows.Children.Count == 0)
            Rows.Children.Add(new TextBlock { Text = "No accounts match.", Margin = new Thickness(14), Foreground = Ui.Brush("SecondaryText") });
    }

    private void SetStats(params (string Label, string Value)[] stats)
    {
        Stats.Children.Clear();
        foreach (var (label, value) in stats)
        {
            var card = new Border { Style = (Style)FindResource("CardBorderStyle"), Padding = new Thickness(16, 12, 16, 12), Margin = new Thickness(0, 0, 10, 0) };
            var panel = new StackPanel();
            panel.Children.Add(new TextBlock { Text = label.ToUpperInvariant(), Style = (Style)FindResource("FieldLabelStyle") });
            panel.Children.Add(new TextBlock { Text = value, FontSize = 26, FontWeight = FontWeights.Bold });
            card.Child = panel;
            Stats.Children.Add(card);
        }
    }

    private static Border Badge(string text, string kind) => new()
    {
        CornerRadius = new CornerRadius(5), Padding = new Thickness(8, 2, 8, 3), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center,
        Background = Ui.Brush(kind == "account" ? "SuccessSurface" : kind == "deleted" ? "ThemeBrush_FF3A1A1E_Background" : "ThemeBrush_FF242429_Background"),
        Child = new TextBlock
        {
            Text = text, FontSize = 10.5, FontWeight = FontWeights.SemiBold,
            Foreground = Ui.Brush(kind == "account" ? "SuccessBrush" : kind == "deleted" ? "DangerBrush" : "SecondaryText"),
        },
    };

    private StackPanel Buttons(params Button[] buttons)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        foreach (var b in buttons) { b.Margin = new Thickness(6, 0, 0, 0); panel.Children.Add(b); }
        return panel;
    }

    private Button Button(string text, Func<Task> action, bool danger = false)
    {
        var button = new Button { Content = text, Style = (Style)FindResource(danger ? "SmallDangerButtonStyle" : "SmallButtonStyle") };
        button.Click += async (_, _) => await action();
        return button;
    }

    private StackPanel Actions21(JsonObject r, string kind, string name)
    {
        var club = r.S("club");
        if (kind == "deleted")
            return Buttons(Button("Restore…", () => Rename21(club, "", "Restore this club", "Type the account name it should belong to.")));
        return Buttons(
            Button(kind == "account" ? "Rename…" : "Name it…", () => Rename21(club, name,
                kind == "account" ? $"Rename \"{name}\"" : "Give this club an account name",
                kind == "account" ? "The club (coins, players, squads) moves to the new name; the player signs in with the new name from now on."
                                  : "This club was made by a device that played without an account. Give it a name and that account owns it from now on.")),
            Button("Delete", () => Delete21(club, string.IsNullOrEmpty(name) ? $"club {club}" : name), danger: true));
    }

    private StackPanel Actions20(JsonObject r, bool enabled)
    {
        var id = r.S("account_id");
        return Buttons(
            Button("Rename…", async () =>
            {
                var name = Ui.Ask($"Rename \"{r.S("username")}\"", "The new user name (and persona name) of this FIFA 20 account.", r.S("username"));
                if (name == null) return;
                if (!AccountName.IsMatch(name)) { Ui.Error("Account names are 3-16 letters, digits, _ . or -."); return; }
                await Change($"Renamed to {name}.", "rename20", id, name);
            }),
            enabled
                ? Button("Disable", async () =>
                {
                    if (Ui.Confirm($"Disable \"{r.S("username")}\"?", "The account is signed out and cannot sign in until you enable it again. Its club is kept.", "Disable", danger: true))
                        await Change("Disabled.", "delete20", id);
                }, danger: true)
                : Button("Enable", () => Change("Enabled.", "restore20", id)));
    }

    private async Task Rename21(string club, string current, string title, string message)
    {
        var name = Ui.Ask(title, message, current);
        if (name == null || name == current) return;
        if (!AccountName.IsMatch(name)) { Ui.Error("Account names are 3-16 letters, digits, _ . or -."); return; }
        if (!Ui.Confirm("Players are disconnected for a few seconds", "The FIFA 21 server restarts once to apply this (the databases are backed up first).", "Continue"))
            return;
        await Change($"Club {club} now belongs to {name}.", "rename21", club, name);
    }

    private async Task Delete21(string club, string label)
    {
        if (!Ui.Confirm($"Delete {label}?", "The club is detached from the account and kept on the server (restorable from \"Deleted\"). " +
                                           "Signing in with this name again starts a new club. The FIFA 21 server restarts once (the databases are backed up first).", "Delete", danger: true))
            return;
        await Change($"{label} was deleted (restorable).", "delete21", club);
    }

    private async Task Change(string done, params string[] args)
    {
        if (_working) return;
        _working = true;
        StatusText.Foreground = Ui.Brush("SecondaryText");
        StatusText.Text = "Working on the server…";
        try
        {
            await Remote.AccountsAsync(args);
            StatusText.Foreground = Ui.Brush("SuccessBrush");
            await LoadAsync();
            StatusText.Foreground = Ui.Brush("SuccessBrush");
            StatusText.Text = done;
        }
        catch (Exception error)
        {
            StatusText.Foreground = Ui.Brush("DangerBrush");
            StatusText.Text = "Not changed: " + error.Message;
        }
        finally { _working = false; }
    }

    // ---- the names every launcher offers
    private static readonly string[] BuiltIn = ReadBuiltIn();

    private static string[] ReadBuiltIn()
    {
        try
        {
            var source = File.ReadAllText(Path.Combine(Paths.Root, "source", "launcher", "AntiRevival.AccountProfiles.cs"));
            var list = Regex.Match(source, @"Defaults = \[(.*?)\];");
            return Regex.Matches(list.Groups[1].Value, "\"([^\"]+)\"").Select(m => m.Groups[1].Value).ToArray();
        }
        catch (IOException) { return []; }
    }

    private void ShowLauncherNames(List<string> server)
    {
        LauncherNames.Children.Clear();
        foreach (var name in BuiltIn.Concat(server).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var removable = server.Contains(name, StringComparer.OrdinalIgnoreCase) && !BuiltIn.Contains(name, StringComparer.OrdinalIgnoreCase);
            var chip = new Border
            {
                CornerRadius = new CornerRadius(12), Padding = new Thickness(10, 3, removable ? 4 : 10, 3), Margin = new Thickness(0, 0, 6, 6),
                Background = Ui.Brush("ThemeBrush_FF242429_Background"),
                ToolTip = removable ? "Added here" : "Built into the launcher",
            };
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(new TextBlock { Text = name, FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center });
            if (removable)
            {
                var x = new Button { Content = "✕", Style = (Style)FindResource("WindowButtonStyle"), Width = 22, Height = 20, FontSize = 9, Margin = new Thickness(4, 0, 0, 0), ToolTip = "Remove from the launchers' list (the club stays)" };
                x.Click += async (_, _) =>
                {
                    if (Ui.Confirm($"Remove \"{name}\" from the list?", "Launchers stop offering this name at their next start. Its club stays on the server.", "Remove"))
                        await Change($"\"{name}\" removed from the launchers' list.", "launcher-remove", name);
                };
                row.Children.Add(x);
            }
            chip.Child = row;
            LauncherNames.Children.Add(chip);
        }
    }

    private void NewName_KeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) Create_Click(sender, e); }

    private async void Create_Click(object sender, RoutedEventArgs e)
    {
        var name = NewName.Text.Trim();
        if (!AccountName.IsMatch(name)) { Ui.Error("Account names are 3-16 letters, digits, _ . or - (no spaces).", "Check the name"); return; }
        var taken = BuiltIn.Concat(_data?["launcherAccounts"]?.AsArray().Select(n => n!.ToString()) ?? []);
        if (taken.Contains(name, StringComparer.OrdinalIgnoreCase)) { Ui.Error($"\"{name}\" is already an account."); return; }
        NewName.Clear();
        await Change($"\"{name}\" created: it appears in every launcher at its next start; its club is made the first time someone plays with it.", "launcher-add", name);
    }
}
