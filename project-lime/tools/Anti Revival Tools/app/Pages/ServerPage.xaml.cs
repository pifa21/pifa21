using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Ellipse = System.Windows.Shapes.Ellipse;

namespace AntiRevival.Tools.Pages;

public partial class ServerPage : UserControl
{
    private readonly string _game, _service, _database, _migrationQuery;
    private bool _busy;

    public ServerPage(string game)
    {
        InitializeComponent();
        _game = game;
        _service = game == "21" ? "ar21-server" : "ar20-server";
        _database = game == "21" ? "ar21" : "antirevival20";
        _migrationQuery = game == "21" ? "SELECT max(version) FROM ultimateteam.schema_migrations" : "SELECT count(*) FROM public.accounts";
        Title.Text = $"FIFA {game} server";
        AddAction("Back up the databases now", false, () => Job("Backing up both databases…", "sudo /usr/local/sbin/antirevival-backup && echo Backup done: $(sudo ls -t /var/backups/antirevival | head -1)"));
        AddAction($"Restart the FIFA {game} server", true, async () =>
        {
            if (Ui.Confirm($"Restart the FIFA {game} server?", "Players in a match are disconnected.", "Restart", danger: true))
                await Job("Restarting…", $"sudo systemctl restart {_service} && sleep 8 && echo {_service}: $(systemctl is-active {_service})");
        });
        if (game == "21")
        {
            AddAction("Upload every portrait and design", false, () => Deploy("--heads", "all", "--content", "--skip-build"));
            AddAction("Rebuild and deploy the server", false, async () =>
            {
                if (Ui.Confirm("Rebuild and deploy the FIFA 21 server?", "Builds the server from this project, backs up the databases, uploads it and restarts it (a few minutes; players are disconnected briefly).", "Deploy"))
                    await Deploy("--heads", "none");
            });
        }
        Loaded += async (_, _) => { if (Tiles.Children.Count == 0) await RefreshAsync(); };
    }

    private void AddAction(string text, bool danger, Func<Task> action)
    {
        var button = new Button { Content = text, Style = (Style)FindResource(danger ? "DangerButtonStyle" : "SettingsButtonStyle"), Height = 38, Margin = new Thickness(0, 0, 8, 8) };
        button.Click += async (_, _) => { if (!_busy) await action(); };
        Actions.Children.Add(button);
    }

    private async Task RefreshAsync()
    {
        RefreshButton.IsEnabled = false;
        try
        {
            var output = await Remote.RunAsync(
                $"echo \"S|$(systemctl is-active {_service})\"; echo \"P|$(systemctl is-active postgresql)\"; " +
                $"echo \"M|$(sudo -u postgres psql -d {_database} -tAc '{_migrationQuery}')\"; echo \"B|$(sudo ls -t /var/backups/antirevival | head -1)\"; " +
                $"echo \"U|$(uptime -p)\"; echo \"D|$(df -h / | tail -1 | awk '{{print $4}}')\"; echo LOG; journalctl -u {_service} -n 80 --no-pager -o short-iso | cut -c1-240");
            var parts = output.Split("LOG\n", 2);
            var values = parts[0].Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split('|', 2)).Where(p => p.Length == 2).ToDictionary(p => p[0], p => p[1].Trim());
            Tiles.Children.Clear();
            Tile("SERVER", values.GetValueOrDefault("S", "?"), values.GetValueOrDefault("S") == "active");
            Tile("DATABASE", _game == "21" ? $"migration {values.GetValueOrDefault("M")}" : $"{values.GetValueOrDefault("M")} accounts", values.GetValueOrDefault("P") == "active");
            Tile("LAST BACKUP", BackupTime(values.GetValueOrDefault("B", "")), true);
            Tile("VPS", $"{values.GetValueOrDefault("U", "").Replace("up ", "up ")} · {values.GetValueOrDefault("D")} free", true);
            LogBox.Text = parts.Length > 1 ? parts[1] : "";
            LogBox.ScrollToEnd();
        }
        catch (Exception error)
        {
            Tiles.Children.Clear();
            Tile("SERVER", "unreachable", false);
            LogBox.Text = error.Message;
        }
        finally { RefreshButton.IsEnabled = true; }
    }

    private static string BackupTime(string name)
    {
        var m = System.Text.RegularExpressions.Regex.Match(name, @"(\d{8})-?(\d{4,6})");
        return m.Success && DateTime.TryParseExact(m.Groups[1].Value + m.Groups[2].Value[..4], "yyyyMMddHHmm", null, System.Globalization.DateTimeStyles.AssumeUniversal, out var t)
            ? Json.When(new DateTimeOffset(t).ToString("o")) : string.IsNullOrEmpty(name) ? "none" : name;
    }

    private void Tile(string label, string value, bool good)
    {
        var card = new Border { Style = (Style)FindResource("CardBorderStyle"), Padding = new Thickness(16, 12, 16, 12), Margin = new Thickness(0, 0, 10, 0) };
        var panel = new StackPanel();
        var head = new StackPanel { Orientation = Orientation.Horizontal };
        head.Children.Add(new Ellipse { Width = 8, Height = 8, Fill = Ui.Brush(good ? "SuccessBrush" : "DangerBrush"), Margin = new Thickness(0, 0, 8, 6), VerticalAlignment = VerticalAlignment.Center });
        head.Children.Add(new TextBlock { Text = label, Style = (Style)FindResource("FieldLabelStyle") });
        panel.Children.Add(head);
        panel.Children.Add(new TextBlock { Text = value, FontSize = 14, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        card.Child = panel;
        Tiles.Children.Add(card);
    }

    private async Task Job(string title, string command)
    {
        _busy = true;
        LogTitle.Text = title.ToUpperInvariant();
        try { LogBox.Text = await Remote.RunAsync(command); }
        catch (Exception error) { LogBox.Text = "FAILED: " + error.Message; }
        finally { _busy = false; LogTitle.Text = "SERVER LOG"; }
        await RefreshAsync();
    }

    private async Task Deploy(params string[] args)
    {
        _busy = true;
        LogTitle.Text = "DEPLOYING";
        LogBox.Clear();
        var code = await Proc.StreamAsync("py", ["-3.14", "-X", "utf8", Path.Combine(Paths.Root, "deploy", "deploy_fifa21.py"), .. args],
            line => Dispatcher.Invoke(() => { LogBox.AppendText(line + Environment.NewLine); LogBox.ScrollToEnd(); }));
        _busy = false;
        if (code == 0) Ui.Info("Deployed: the server is running with it.", "Done"); else Ui.Error("The deploy failed. See the log.");
        LogTitle.Text = "SERVER LOG";
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => _ = RefreshAsync();
}
