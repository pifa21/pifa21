using System.Windows;
using System.Windows.Controls;
using AntiRevival.Tools.Pages;

namespace AntiRevival.Tools;

public partial class MainWindow : Window
{
    private sealed record NavItem(string Key, string Text, string Icon, Func<UserControl> Make);

    private readonly Dictionary<string, UserControl> _pages = [];
    private readonly Dictionary<string, string> _lastPage = new() { ["21"] = "21-cards", ["20"] = "20-accounts" };
    private string _game = "21";

    private static readonly NavItem[] Fifa21 =
    [
        new("21-cards", "Cards", "", () => new CardsPage()),
        new("21-custom", "Custom Cards", "", () => new CustomCardsPage()),
        new("21-designs", "Card designs", "", () => new DesignsPage()),
        new("21-gametools", "Game tools", "", () => new GameToolsPage()),
        new("21-accounts", "Accounts", "", () => new AccountsPage("21")),
        new("21-server", "Server", "", () => new ServerPage("21")),
        new("21-panel", "Admin Panel", "", () => new PanelPage("21")),
    ];
    private static readonly NavItem[] Fifa20 =
    [
        new("20-accounts", "Accounts", "", () => new AccountsPage("20")),
        new("20-server", "Server", "", () => new ServerPage("20")),
        new("20-panel", "Admin Panel", "", () => new PanelPage("20")),
    ];
    private static readonly NavItem[] General =
    [
        new("tournaments", "Tournaments", "", () => new TournamentsPage()),
        new("discord", "Discord & players", "", () => new DiscordPage()),
        new("activity", "Launcher activity", "", () => new ActivityPage()),
        new("signin", "Admin sign-in", "", () => new SignInPage()),
        new("launcher", "Launcher updates", "", () => new LauncherPage()),
    ];

    public MainWindow()
    {
        InitializeComponent();
        if (Environment.GetEnvironmentVariable("ANTIREVIVAL_TOOLS_SNAPSHOTS") is { Length: > 0 }) SnapshotHook.Visibility = Visibility.Visible;
        BuildNav();
        Loaded += async (_, _) =>
        {
            var server = CheckServerAsync();
            try
            {
                EngineText.Text = "Starting the card engine…";
                await Backend.Instance.StartAsync();
                EngineText.Text = "Card engine ready";
            }
            catch (Exception error) { EngineText.Text = "Card engine: " + error.Message; }
            await server;
        };
    }

    private void BuildNav()
    {
        NavPanel.Children.Clear();
        void Header(string text) => NavPanel.Children.Add(new TextBlock { Text = text, Style = (Style)FindResource("NavHeaderStyle") });
        void Items(IEnumerable<NavItem> items)
        {
            foreach (var item in items)
            {
                var radio = new RadioButton { Content = item.Text, Tag = item.Icon, GroupName = "Nav", Style = (Style)FindResource("SideNavStyle"), DataContext = item };
                radio.Checked += (_, _) => Show(item);
                NavPanel.Children.Add(radio);
            }
        }
        Header(_game == "21" ? "FIFA 21" : "FIFA 20");
        Items(_game == "21" ? Fifa21 : Fifa20);
        Header("BOTH GAMES");
        Items(General);
        var want = _lastPage[_game];
        var radios = NavPanel.Children.OfType<RadioButton>().ToList();
        (radios.FirstOrDefault(r => ((NavItem)r.DataContext).Key == want) ?? radios[0]).IsChecked = true;
    }

    private void Show(NavItem item)
    {
        _lastPage[_game] = item.Key;
        if (!_pages.TryGetValue(item.Key, out var page)) _pages[item.Key] = page = item.Make();
        else if (page is CustomCardsPage cards) cards.Reload();
        PageHost.Content = page;
    }

    /// <summary>Custom Cards > Edit image: the Cards page, editing that card's picture.</summary>
    public void EditCardImage(long card)
    {
        NavPanel.Children.OfType<RadioButton>().First(r => ((NavItem)r.DataContext).Key == "21-cards").IsChecked = true;
        _ = ((CardsPage)_pages["21-cards"]).EditCardAsync(card);
    }

    private async Task CheckServerAsync()
    {
        try
        {
            using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(8) };
            var latest = System.Text.Json.Nodes.JsonNode.Parse(await http.GetStringAsync($"http://{Paths.Server}/launcher/latest.json?from=tools"));
            ServerDot.Fill = (System.Windows.Media.Brush)FindResource("SuccessBrush");
            ServerText.Text = $"Server online · launcher {latest.S("version")}";
        }
        catch (Exception)
        {
            ServerDot.Fill = (System.Windows.Media.Brush)FindResource("DangerBrush");
            ServerText.Text = "Server unreachable";
        }
    }

    private void Game_Checked(object sender, RoutedEventArgs e)
    {
        if (NavPanel == null) return;
        _game = Fifa20Radio.IsChecked == true ? "20" : "21";
        BuildNav();
    }

    private int _snapshot;

    private void SnapshotHook_Click(object sender, RoutedEventArgs e)
    {
        var dir = Environment.GetEnvironmentVariable("ANTIREVIVAL_TOOLS_SNAPSHOTS")!;
        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this);
        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap((int)(ActualWidth * dpi.DpiScaleX), (int)(ActualHeight * dpi.DpiScaleY),
            dpi.PixelsPerInchX, dpi.PixelsPerInchY, System.Windows.Media.PixelFormats.Pbgra32);
        bitmap.Render(this);
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
        using var file = System.IO.File.Create(System.IO.Path.Combine(dir, $"shot{++_snapshot}.png"));
        encoder.Save(file);
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Maximize_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        Remote.CloseTunnels();
        Backend.Instance.Dispose();
    }

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        RootGrid.Margin = WindowState == WindowState.Maximized ? new Thickness(7) : new Thickness(0);
    }
}
