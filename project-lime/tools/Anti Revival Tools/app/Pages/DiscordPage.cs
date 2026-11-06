using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;

namespace AntiRevival.Tools.Pages;

/// <summary>
/// Anti Grind's Discord sign-in and players (the hub): which Discord settings the VPS has (never their values), setting the
/// client secret / bot token (sent to the VPS through stdin only, kept in /etc/antirevival/hub.env), the server invite, and
/// every Discord user: their game account (link an existing account so a player keeps their clubs), block, test notification.
/// </summary>
public sealed class DiscordPage : UserControl
{
    private readonly StackPanel _content = new();

    public DiscordPage()
    {
        Foreground = Ui.Brush("PrimaryText");
        var root = new DockPanel();
        var head = new Grid();
        var titles = new StackPanel();
        titles.Children.Add(new TextBlock { Text = "Discord & players", Style = (Style)FindResource("PageTitleStyle") });
        titles.Children.Add(new TextBlock { Text = "Players sign in to the launcher with Discord. Each Discord account plays one game account (its clubs in both games).", Style = (Style)FindResource("PageSubtitleStyle") });
        head.Children.Add(titles);
        var refresh = new Button { Content = "Refresh", Width = 100, Height = 38, Style = (Style)FindResource("SettingsButtonStyle"), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top };
        refresh.Click += (_, _) => _ = LoadAsync();
        head.Children.Add(refresh);
        DockPanel.SetDock(head, Dock.Top);
        root.Children.Add(head);
        root.Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _content });
        Content = root;
        Loaded += (_, _) => _ = LoadAsync();
    }

    private async Task LoadAsync()
    {
        _content.Children.Clear();
        _content.Children.Add(Muted("Reading from the hub…"));
        JsonObject status, users;
        try
        {
            status = await Remote.HubAsync("GET", "/admin/status");
            users = await Remote.HubAsync("GET", "/admin/users");
        }
        catch (Exception error)
        {
            _content.Children.Clear();
            _content.Children.Add(Muted("The hub did not answer: " + error.Message));
            return;
        }
        _content.Children.Clear();
        var discord = status["discord"]!.AsObject();

        // Discord application settings
        var app = new StackPanel();
        app.Children.Add(Section("Discord application"));
        app.Children.Add(Line("Application (client) id", discord.S("clientId")));
        app.Children.Add(Line("Redirect URI (add it in the Developer Portal → OAuth2 → Redirects)", discord.S("redirectUri")));
        app.Children.Add(Line("Client secret", discord["clientSecret"]?.GetValue<bool>() == true ? "set (hidden)" : "NOT SET: players cannot sign in"));
        app.Children.Add(Line("Bot token (optional: adds players to the server, match DMs)", discord["botToken"]?.GetValue<bool>() == true ? "set (hidden)" : "not set"));
        app.Children.Add(Line("Discord server id (optional, with the bot)", discord.S("guildId", "not set")));
        app.Children.Add(Line("Server invite (launcher's Discord button)", discord.S("invite", "not set")));
        var buttons = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
        buttons.Children.Add(Btn("Set client secret", (_, _) => _ = SetSecretAsync("DISCORD_CLIENT_SECRET", "Client secret", "Developer Portal → your application → OAuth2 → Client Secret (Reset Secret shows it once).")));
        buttons.Children.Add(Btn("Set bot token", (_, _) => _ = SetSecretAsync("DISCORD_BOT_TOKEN", "Bot token", "Developer Portal → Bot → Reset Token. The bot must be in your server with Create Instant Invite.")));
        buttons.Children.Add(Btn("Set server id", (_, _) => _ = SetValueAsync("DISCORD_GUILD_ID", "Discord server id", "Right-click your server in Discord (Developer Mode on) → Copy Server ID.", discord.S("guildId"))));
        buttons.Children.Add(Btn("Set invite link", (_, _) => _ = SetValueAsync("DISCORD_INVITE", "Server invite", "A permanent invite, e.g. https://discord.gg/abcd1234.", discord.S("invite"))));
        app.Children.Add(buttons);
        _content.Children.Add(Card(app));

        // Discord username -> existing account: applied at every sign-in (the Discord account is the player's identity)
        var links = status["accountLinks"] as JsonObject ?? new JsonObject();
        var linkPanel = new StackPanel();
        linkPanel.Children.Add(Section("Account links (Discord username → account)"));
        linkPanel.Children.Add(Muted("A Discord user with one of these usernames gets that account (and its clubs) when they sign in. Anyone else gets a new account named after their Discord username."));
        foreach (var (discordName, account) in links)
            linkPanel.Children.Add(Line("@" + discordName, account?.ToString() ?? ""));
        linkPanel.Children.Add(Btn("Edit links", (_, _) =>
        {
            var text = Ui.Ask("Account links", "discord_username = account, separated by ; (saved on the server).",
                string.Join("; ", links.Select(kv => $"{kv.Key} = {kv.Value}")), "Save");
            if (text is null) return;
            var map = new JsonObject();
            foreach (var pair in text.Split([';', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = pair.Split('=', 2, StringSplitOptions.TrimEntries);
                if (parts.Length == 2 && parts[0].Length > 0) map[parts[0].TrimStart('@').ToLowerInvariant()] = parts[1];
            }
            _ = Act(() => Remote.HubAsync("POST", "/admin/settings", new JsonObject { ["accountLinks"] = map }));
        }));
        _content.Children.Add(Card(linkPanel));

        // Players
        var list = users["users"]!.AsArray().OfType<JsonObject>().ToList();
        var players = new StackPanel();
        players.Children.Add(Section($"Players ({list.Count})"));
        players.Children.Add(Muted("A player's first sign-in keeps the account their PC played before, unless another Discord account already has it. Link moves an account to this Discord user (its clubs come with it)."));
        foreach (var u in list)
        {
            string id = u.S("discordId");
            bool blocked = u["blocked"]?.GetValue<bool>() == true;
            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.3, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(Ui.Text($"{(u.S("globalName").Length > 0 ? u.S("globalName") : u.S("username"))}  @{u.S("username")}" + (blocked ? "  · BLOCKED" : "")));
            var account = Ui.Text($"account {u.S("account", "none")}  ·  {id}  ·  seen {(u.L("lastSeen") > 0 ? DateTimeOffset.FromUnixTimeSeconds(u.L("lastSeen")).ToLocalTime().ToString("d MMM HH:mm") : "never")}", "MutedCellStyle");
            Grid.SetColumn(account, 1);
            row.Children.Add(account);
            var act = new StackPanel { Orientation = Orientation.Horizontal };
            act.Children.Add(Small("Link account", (_, _) =>
            {
                var name = Ui.Ask("Link a game account", $"The game account @{u.S("username")} plays (3-16 letters, digits, . _ -). If another Discord user has it, they lose it.", u.S("account"), "Link");
                if (!string.IsNullOrWhiteSpace(name)) _ = Act(() => Remote.HubAsync("POST", $"/admin/users/{id}/link", new JsonObject { ["account"] = name }));
            }));
            act.Children.Add(Small("Test notification", (_, _) => _ = Act(() => Remote.HubAsync("POST", "/admin/notify-test", new JsonObject { ["discordId"] = id }))));
            act.Children.Add(Small(blocked ? "Unblock" : "Block", (_, _) =>
            {
                if (blocked || Ui.Confirm("Block", $"Block @{u.S("username")}? They are signed out and cannot sign in.", "Block", danger: true))
                    _ = Act(() => Remote.HubAsync("POST", $"/admin/users/{id}/block", new JsonObject { ["blocked"] = !blocked }));
            }, danger: !blocked));
            Grid.SetColumn(act, 2);
            row.Children.Add(act);
            players.Children.Add(new Border { Style = (Style)FindResource("RowStyle"), Child = row });
        }
        if (list.Count == 0) players.Children.Add(Muted("Nobody has signed in with Discord yet."));
        _content.Children.Add(Card(players));
    }

    private async Task SetSecretAsync(string name, string title, string help)
    {
        // A password box: the secret is never shown, logged or stored on this PC.
        var box = new PasswordBox { Style = (Style)FindResource("FieldPasswordStyle"), Margin = new Thickness(0, 10, 0, 0) };
        var panel = new StackPanel();
        panel.Children.Add(Muted(help));
        panel.Children.Add(box);
        var window = new Window
        {
            Title = title, Owner = Application.Current.MainWindow, Width = 460, SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Ui.Brush("PanelRaised"), Foreground = Ui.Brush("PrimaryText"), ResizeMode = ResizeMode.NoResize,
        };
        var save = new Button { Content = "Save on the server", Height = 38, Margin = new Thickness(0, 14, 0, 0), Style = (Style)FindResource("ActionButtonStyle"), IsDefault = true };
        save.Click += (_, _) => window.DialogResult = true;
        panel.Children.Add(save);
        window.Content = new Border { Padding = new Thickness(20), Child = panel };
        window.Loaded += (_, _) => box.Focus();
        if (window.ShowDialog() != true || box.Password.Length == 0) return;
        string secret = box.Password;
        box.Clear();
        await Act(() => Remote.HubSetAsync(name, secret, secret: true));
    }

    private Task SetValueAsync(string name, string title, string help, string current)
    {
        var value = Ui.Ask(title, help + " Leave empty to clear it.", current);
        return value is null ? Task.CompletedTask : Act(() => Remote.HubSetAsync(name, value, secret: false));
    }

    private async Task Act(Func<Task> work)
    {
        try { await work(); }
        catch (Exception error) { Ui.Error(error.Message, "The hub refused"); }
        await LoadAsync();
    }

    private Task Act(Func<Task<JsonObject>> work) => Act(async () => { await work(); });

    private Border Card(UIElement child) => new() { Style = (Style)FindResource("CardBorderStyle"), Padding = new Thickness(18, 14, 18, 14), Margin = new Thickness(0, 0, 0, 12), Child = child };
    private TextBlock Section(string text) => new() { Text = text, Style = (Style)FindResource("SectionTitleStyle"), Margin = new Thickness(0, 0, 0, 6) };
    private static TextBlock Muted(string text) => new() { Text = text, FontSize = 11.5, Foreground = Ui.Brush("SecondaryText"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 6) };

    private static UIElement Line(string label, string value)
    {
        var g = new Grid { Margin = new Thickness(0, 3, 0, 3) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.4, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.Children.Add(Ui.Text(label, "MutedCellStyle"));
        var v = Ui.Text(value);
        Grid.SetColumn(v, 1);
        g.Children.Add(v);
        return g;
    }

    private Button Btn(string text, RoutedEventHandler click)
    {
        var b = new Button { Content = text, Height = 38, Margin = new Thickness(0, 0, 8, 6), Padding = new Thickness(14, 0, 14, 0), Style = (Style)FindResource("SettingsButtonStyle") };
        b.Click += click;
        return b;
    }

    private Button Small(string text, RoutedEventHandler click, bool danger = false)
    {
        var b = new Button { Content = text, Margin = new Thickness(0, 0, 6, 0), Style = (Style)FindResource(danger ? "SmallDangerButtonStyle" : "SmallButtonStyle") };
        b.Click += click;
        return b;
    }
}
