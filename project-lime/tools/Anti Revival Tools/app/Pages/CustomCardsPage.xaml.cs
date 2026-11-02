using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace AntiRevival.Tools.Pages;

public sealed class CustomCard : INotifyPropertyChanged
{
    public JsonObject Data { get; init; } = new();
    public long Id => Data.L("id");
    public string Label => Data.S("label");
    public bool Disabled => Data["disabled"]?.GetValue<bool>() == true;
    public bool AddedByTools => Data["addedByTools"]?.GetValue<bool>() == true;
    public JsonObject? Live { get; set; }   // the server's catalogue row (antirevival-accounts cards), null: not on the server
    public long Clubs => Live.L("clubs");
    public string Detail => $"{Data.S("rating")} {Data.S("position")}  ·  {Data.S("design")}  ·  {Data.S("club")}  ·  id {Id}";
    public string WhereText => string.Join("  ·  ", Data["where"]!.AsArray().Select(w => w!.ToString()));
    public string Badge => Disabled ? "Disabled" : Live == null ? "Not on server" : Clubs > 0 ? $"Live · {Clubs} club{(Clubs == 1 ? "" : "s")}" : "Live";
    public Brush BadgeBack => Ui.Brush(Disabled ? "ThemeBrush_FF3A1A1E_Background" : Live == null ? "WarningSurface" : "SuccessSurface");
    public Brush BadgeFore => Ui.Brush(Disabled ? "DangerBrush" : Live == null ? "WarningBrush" : "SuccessBrush");
    private BitmapImage? _thumb;
    public BitmapImage? Thumb { get => _thumb; set { _thumb = value; Changed(); } }
    public override string ToString() => Label;
    public event PropertyChangedEventHandler? PropertyChanged;
    public void Changed([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>FIFA 21 custom cards (backend cardkit.custom_cards + antirevival-accounts cards on the VPS).</summary>
public partial class CustomCardsPage : UserControl
{
    private List<CustomCard> _cards = [];
    private JsonObject? _server;
    private bool _busy;

    public CustomCardsPage()
    {
        InitializeComponent();
        FilterBox.ItemsSource = new[] { "All cards", "Added with Anti Revival Tools", "Live on the server", "Owned by clubs", "Disabled", "Not on the server" };
        FilterBox.SelectedIndex = 0;
        Loaded += async (_, _) => { if (_cards.Count == 0) await LoadAsync(); };
    }

    private async Task LoadAsync(long? select = null)
    {
        RefreshButton.IsEnabled = false;
        StatusText.Text = "Reading the cards…";
        try
        {
            var local = Backend.Instance.CallAsync("cards");
            try { _server = await Remote.AccountsAsync("cards"); }
            catch (Exception error) { _server = null; StatusText.Text = "The server could not be read: " + error.Message; }
            var live = _server?["cards"]?.AsArray().ToDictionary(c => c.L("id"), c => c!.AsObject()) ?? [];
            _cards = (await local)["cards"]!.AsArray().Select(c => new CustomCard { Data = c!.AsObject() }).ToList();
            foreach (var card in _cards) card.Live = live.GetValueOrDefault(card.Id);
            Show();
            SetStats();
            if (_server != null) StatusText.Text = $"Read {DateTime.Now:HH:mm:ss}. The server is at migration {_server.S("migration")}.";
            if (select != null) CardList.SelectedItem = _cards.FirstOrDefault(c => c.Id == select);
            _ = LoadThumbsAsync(_cards.ToList());
        }
        catch (Exception error) { StatusText.Text = "Could not read the cards: " + error.Message; }
        finally { RefreshButton.IsEnabled = true; }
    }

    private async Task LoadThumbsAsync(List<CustomCard> cards)
    {
        foreach (var card in cards.Where(c => c.Thumb == null))
        {
            try { card.Thumb = Ui.Load((await Backend.Instance.CallAsync("cardthumb", new JsonObject { ["card"] = card.Id })).S("thumb")); }
            catch (Exception) { }
            if (CardList.SelectedItem == card) DetailImage.Source = card.Thumb;
        }
    }

    private void SetStats()
    {
        Stats.Children.Clear();
        foreach (var (label, value) in new[]
                 {
                     ("CUSTOM CARDS", _cards.Count.ToString()), ("LIVE ON THE SERVER", _cards.Count(c => c.Live != null).ToString()),
                     ("OWNED BY CLUBS", _cards.Count(c => c.Clubs > 0).ToString()), ("DISABLED", _cards.Count(c => c.Disabled).ToString()),
                 })
        {
            var card = new Border { Style = (Style)FindResource("CardBorderStyle"), Padding = new Thickness(16, 12, 16, 12), Margin = new Thickness(0, 0, 10, 0) };
            var panel = new StackPanel();
            panel.Children.Add(new TextBlock { Text = label, Style = (Style)FindResource("FieldLabelStyle") });
            panel.Children.Add(new TextBlock { Text = value, FontSize = 24, FontWeight = FontWeights.Bold });
            card.Child = panel;
            Stats.Children.Add(card);
        }
    }

    private void Filter_Changed(object sender, RoutedEventArgs e) => Show();

    private void Show()
    {
        if (CardList == null) return;
        var q = Search.Text.Trim().ToLowerInvariant();
        var selected = CardList.SelectedItem;
        CardList.ItemsSource = _cards.Where(c => FilterBox.SelectedIndex switch
            {
                1 => c.AddedByTools, 2 => c.Live != null, 3 => c.Clubs > 0, 4 => c.Disabled, 5 => c.Live == null, _ => true,
            })
            .Where(c => q.Length == 0 || $"{c.Label} {c.Detail}".ToLowerInvariant().Contains(q)).ToList();
        CardList.SelectedItem = selected;
    }

    private void Card_Selected(object sender, SelectionChangedEventArgs e)
    {
        if (CardList.SelectedItem is not CustomCard card)
        {
            DetailPanel.Visibility = Visibility.Collapsed;
            DetailEmpty.Visibility = Visibility.Visible;
            return;
        }
        DetailPanel.Visibility = Visibility.Visible;
        DetailEmpty.Visibility = Visibility.Collapsed;
        DetailImage.Source = card.Thumb;
        DetailTitle.Text = card.Label;
        DetailSub.Text = card.Detail;
        ToggleButton.Content = card.Disabled ? "Enable" : "Disable";
        var canDelete = card.AddedByTools && card.Live == null && card.Data["newest"]?.GetValue<bool>() == true;
        DeleteButton.IsEnabled = canDelete && !_busy;
        ActionNote.Text = canDelete ? "Delete removes this card from the project completely (it never reached the server)."
            : card.Live != null ? $"On the server{(card.Clubs > 0 ? $" and owned by {card.Clubs} club{(card.Clubs == 1 ? "" : "s")} ({card.Live.L("copies")} cop{(card.Live.L("copies") == 1 ? "y" : "ies")})" : "")}: it cannot be deleted without taking players from clubs. Disable stops every pick and pack giving it out."
            : card.AddedByTools ? "Only the newest card added here can be deleted; delete the newer ones first."
            : "Part of a built-in card set (its migration adds others too): disable it instead.";
        GameInfo.Children.Clear();
        foreach (var where in card.Data["where"]!.AsArray()) GameInfo.Children.Add(Line("•  " + where, card.Disabled ? "MutedBrush" : "PrimaryText", card.Disabled));
        if (card.Disabled) GameInfo.Children.Add(Line("Disabled: no pick or pack gives it out. Owned copies stay; the Admin Panel can still give it.", "DangerBrush"));
        ServerInfo.Children.Clear();
        if (_server == null) ServerInfo.Children.Add(Line("The server could not be read.", "WarningBrush"));
        else if (card.Live == null) ServerInfo.Children.Add(Line("Not on the server yet (deploy it from FIFA 21 > Server).", "WarningBrush"));
        else
        {
            ServerInfo.Children.Add(Line($"In the catalogue as \"{card.Live.S("label")}\" (rating {card.Live.S("rating")})", "SuccessBrush"));
            ServerInfo.Children.Add(Line($"Owned by {card.Clubs} club{(card.Clubs == 1 ? "" : "s")}, {card.Live.L("copies")} cop{(card.Live.L("copies") == 1 ? "y" : "ies")}"));
            var portrait = _server["portraits"]!.AsArray().Any(p => p!.GetValue<long>() == card.Id);
            ServerInfo.Children.Add(Line(portrait ? $"Portrait: /opt/antirevival/fifa21/data/ultimateteam21/custom-playerheads/p{card.Id}.dds" : "Portrait missing on the server", portrait ? "SecondaryText" : "DangerBrush"));
            var serverDisabled = _server["disabled"]!.AsArray().Any(p => p!.GetValue<long>() == card.Id);
            if (serverDisabled != card.Disabled) ServerInfo.Children.Add(Line(serverDisabled ? "Disabled on the server" : "Not yet disabled on the server", "WarningBrush"));
        }
        ServerInfo.Children.Add(Line($"Migration: {card.Data.S("migration", "–")}", "SecondaryText"));
        FileInfo.Children.Clear();
        foreach (var file in card.Data["files"]!.AsArray().Select(f => f!.ToString()).Where(f => f.Length > 0))
        {
            var row = new Grid { Margin = new Thickness(0, 0, 0, 4) };
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var exists = File.Exists(file);
            row.Children.Add(new TextBlock
            {
                Text = Path.GetRelativePath(Paths.Root, file), FontSize = 11, TextWrapping = TextWrapping.Wrap, ToolTip = file,
                Foreground = Ui.Brush(exists ? "SecondaryText" : "DangerBrush"), VerticalAlignment = VerticalAlignment.Center,
            });
            if (exists)
            {
                var open = new Button { Content = "Show", Style = (Style)FindResource("SmallButtonStyle"), Height = 26, Margin = new Thickness(6, 0, 0, 0) };
                open.Click += (_, _) => Process.Start("explorer.exe", $"/select,\"{file}\"");
                Grid.SetColumn(open, 1);
                row.Children.Add(open);
            }
            FileInfo.Children.Add(row);
        }
    }

    private static TextBlock Line(string text, string brush = "PrimaryText", bool strike = false) => new()
    {
        Text = text, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 4), Foreground = Ui.Brush(brush),
        TextDecorations = strike ? TextDecorations.Strikethrough : null,
    };

    private async void Toggle_Click(object sender, RoutedEventArgs e)
    {
        if (CardList.SelectedItem is not CustomCard card || _busy) return;
        var disable = !card.Disabled;
        var message = disable
            ? $"{card.Label} stops being given out by every pick and pack. Clubs that own it keep it; the Admin Panel can still give it. The FIFA 21 server restarts once (the databases are backed up first)."
            : $"{card.Label} goes back into its picks and packs. The FIFA 21 server restarts once (the databases are backed up first).";
        if (!Ui.Confirm(disable ? "Disable this card?" : "Enable this card?", message, disable ? "Disable" : "Enable", danger: disable)) return;
        await RunAsync("cardstate", new JsonObject { ["ids"] = new JsonArray(card.Id), ["disabled"] = disable }, card.Id,
            disable ? $"{card.Label} is disabled." : $"{card.Label} is enabled.");
    }

    private void Edit_Click(object sender, RoutedEventArgs e)
    {
        if (CardList.SelectedItem is CustomCard card) ((MainWindow)Application.Current.MainWindow).EditCardImage(card.Id);
    }

    /// <summary>Called when the page is shown again (after editing a picture): fresh thumbnails and server state.</summary>
    public void Reload() => _ = LoadAsync((CardList.SelectedItem as CustomCard)?.Id);

    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (CardList.SelectedItem is not CustomCard card || _busy) return;
        if (!Ui.Confirm("Delete this card?", $"{card.Label} is removed from the project: its data, rules entry, portrait and migration. It never reached the server.", "Delete", danger: true)) return;
        await RunAsync("carddelete", new JsonObject { ["id"] = card.Id }, null, $"{card.Label} was deleted.");
    }

    private async Task RunAsync(string job, JsonObject spec, long? select, string done)
    {
        _busy = true;
        ToggleButton.IsEnabled = DeleteButton.IsEnabled = false;
        Progress.Visibility = LogBox.Visibility = Visibility.Visible;
        Progress.Value = 0;
        LogBox.Clear();
        var result = await Backend.PipelineAsync(job, spec, line => Dispatcher.Invoke(() =>
        {
            if (line.StartsWith("STAGE ")) Progress.Value = int.Parse(line[6..].Split('/')[0]) - 0.5;
            LogBox.AppendText(line + Environment.NewLine);
            LogBox.ScrollToEnd();
        }));
        var ok = result["ok"]?.GetValue<bool>() == true;
        _busy = false;
        ToggleButton.IsEnabled = true;
        Progress.Visibility = Visibility.Collapsed;
        if (ok) Ui.Info(done, "Done"); else Ui.Error(result.S("error", "See the log."), "Not changed");
        await LoadAsync(select);
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => _ = LoadAsync((CardList.SelectedItem as CustomCard)?.Id);
}
