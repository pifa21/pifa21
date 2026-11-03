using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace AntiRevival.Tools.Pages;

public sealed class DesignItem
{
    public int Flag { get; init; }
    public string Name { get; init; } = "";
    public string Group { get; init; } = "";
    public BitmapImage? Thumb { get; init; }
    public string Tip => $"{Name} · {Group} · rarity {Flag}";
    public override string ToString() => Name;
}

/// <summary>One background-removal tool's result: its cut-out and the card it makes.</summary>
public sealed class ToolResult : INotifyPropertyChanged
{
    public string Model { get; init; } = "";
    public string Label { get; init; } = "";
    public string Note { get; init; } = "";
    public bool Fade { get; init; } = true;
    public string? IconCut { get; set; }     // the same cut-out with the Icon look (made when the option is on)   // false: a card's installed portrait (its fades are already in it)
    public string? Cut { get; set; }
    public double[]? Place { get; set; }
    public bool Face { get; set; }
    private string _status = "Waiting";
    private Brush _statusBrush = Ui.Brush("SecondaryText");
    private BitmapImage? _cutImage, _cardImage;
    public string Status { get => _status; set => Set(ref _status, value); }
    public Brush StatusBrush { get => _statusBrush; set => Set(ref _statusBrush, value); }
    public BitmapImage? CutImage { get => _cutImage; set => Set(ref _cutImage, value); }
    public BitmapImage? CardImage { get => _cardImage; set => Set(ref _cardImage, value); }
    public override string ToString() => Label;
    public event PropertyChangedEventHandler? PropertyChanged;
    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

public partial class CardsPage : UserControl
{
    // The portrait template of every custom card (backend/cardkit.py): 880 x 1024, the head at (600, ~190).
    private const double TemplateW = 880, ZoomX = 600, ZoomY = 190;

    private List<DesignItem> _designs = [];
    private List<ToolResult> _tools = [];
    private ToolResult? _tool;
    private double[]? _place, _autoPlace;
    private string? _rid;
    private JsonObject? _club;
    private int _rating = 90;
    private Dictionary<string, int> _attrs = [];
    private readonly TextBox[] _faceBoxes = new TextBox[6];
    private readonly TextBlock[] _faceLabels = new TextBlock[6];
    private readonly Dictionary<string, TextBox> _attrBoxes = [];
    private JsonArray? _groups;
    private bool _updating, _rendering, _dirty, _busy;
    private double _headScale = 1, _renderedWidth = 1;
    private Point? _drag;
    private string? _lastCard;
    private int _pictureRun;
    private long? _editCard;      // editing an installed card's picture (Custom Cards > Edit image)
    private string? _editName, _editLabel;

    public CardsPage()
    {
        InitializeComponent();
        for (var i = 0; i < 6; i++)
        {
            var n = i;
            var box = new TextBox { Style = (Style)FindResource("StatBoxStyle"), Text = "–" };
            box.LostFocus += (_, _) => FaceCommit(n);
            box.KeyDown += (_, e) => { if (e.Key == Key.Enter) FaceCommit(n); };
            var label = new TextBlock { FontSize = 13, FontWeight = FontWeights.Bold, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Width = 34 };
            _faceBoxes[i] = box;
            System.Windows.Automation.AutomationProperties.SetAutomationId(box, $"Face{i}");
            _faceLabels[i] = label;
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
            row.Children.Add(box);
            row.Children.Add(label);
            FaceGrid.Children.Add(row);
        }
        PlayerBox.Source = async q => (await Backend.Instance.CallAsync("players", new JsonObject { ["q"] = q }))["items"]!.AsArray()
            .Select(p => new Suggestion(p.S("label"), p.S("detail"), p.S("rid"))).ToList();
        PlayerBox.Picked += s => _ = PickPlayerAsync((string)s.Value);
        ClubBox.Source = async q => (await Backend.Instance.CallAsync("clubs", new JsonObject { ["q"] = q }))["items"]!.AsArray()
            .Select(c => new Suggestion(c.S("name"), $"Club {c.S("team")} · league {c.S("league")}", c!.AsObject())).ToList();
        ClubBox.Picked += s => { _club = ((JsonObject)s.Value).DeepClone().AsObject(); Render(); };
        ClubBox.Edited += () => _club = null;
        Loaded += async (_, _) => await InitAsync();
    }

    private async Task InitAsync()
    {
        if (_designs.Count > 0) return;
        try
        {
            var init = await Backend.Instance.CallAsync("init");
            _designs = init["designs"]!.AsArray().Select(d => new DesignItem
            {
                Flag = (int)d.L("flag"), Name = d.S("name"), Group = d.S("group"), Thumb = Ui.Load(d.S("thumb")),
            }).ToList();
            PositionBox.ItemsSource = init["positions"]!.AsArray().Select(p => p!.ToString()).ToList();
            PositionBox.SelectedItem = "ST";
            _tools = init["models"]!.AsArray().Where(m => m!["available"]!.GetValue<bool>())
                .Select(m => new ToolResult { Model = m.S("id"), Label = m.S("label"), Note = m.S("note") }).ToList();
            _tools.Add(new ToolResult { Model = "none", Label = "Keep as is", Note = "For a picture that already has no background" });
            ToolList.ItemsSource = _tools;
            DesignList.ItemsSource = _designs;
            DesignList.SelectedIndex = 0;
            CardEmptyText.Text = "Pick a player to see the card.";
        }
        catch (Exception error)
        {
            CardEmptyText.Text = "The card engine could not start: " + error.Message;
            System.Diagnostics.Trace.WriteLine(error);
            File.WriteAllText(Path.Combine(Path.GetTempPath(), "ar-tools-error.txt"), error.ToString());
        }
    }

    // ------------------------------------------------------------------ picture
    private void Choose_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "Player picture", Filter = "Pictures|*.png;*.jpg;*.jpeg;*.webp" };
        if (dialog.ShowDialog() == true) _ = PrepareAsync(dialog.FileName);
    }

    private void Picture_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void Picture_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } files
            && new[] { ".png", ".jpg", ".jpeg", ".webp" }.Contains(Path.GetExtension(files[0]).ToLowerInvariant()))
            _ = PrepareAsync(files[0]);
    }

    /// <summary>Every tool cuts the player out, fastest first; the first result is shown at once, pick another any time.</summary>
    private async Task PrepareAsync(string photo)
    {
        var run = ++_pictureRun;
        PictureText.Text = Path.GetFileName(photo);
        foreach (var t in _tools)
        {
            t.Cut = null; t.Place = null; t.CutImage = null; t.CardImage = null;
            t.Status = "Waiting"; t.StatusBrush = Ui.Brush("SecondaryText");
        }
        ToolList.SelectedItem = null;
        _tool = null;
        var already = IsCutOut(photo);
        // Fastest first: the first picture appears in seconds while the slower, finer tools still work.
        var order = _tools.OrderBy(t => t.Model switch { "none" => already ? -1 : 9, "u2net_human_seg" => 0, "isnet-general-use" => 1, _ => 2 }).ToList();
        foreach (var tool in order)
        {
            if (run != _pictureRun) return;
            tool.Status = "Removing the background…";
            tool.StatusBrush = Ui.Brush("WarningBrush");
            try
            {
                var r = await Backend.Instance.CallAsync("cutout", new JsonObject { ["path"] = photo, ["model"] = tool.Model });
                if (run != _pictureRun) return;
                tool.Cut = r.S("cut");
                tool.Place = r["place"]!.AsArray().Select(v => v!.GetValue<double>()).ToArray();
                tool.Face = r["face"]!.GetValue<bool>();
                if (IconCheck.IsChecked == true) await EnsureIconAsync(tool);
                tool.CutImage = Ui.Load(Cut(tool));
                tool.Status = $"{(tool.Face ? "Face found, framed" : "No face found: place by hand")} · {r["seconds"]} s";
                tool.StatusBrush = Ui.Brush(tool.Face ? "SuccessBrush" : "WarningBrush");
                if (ToolList.SelectedItem == null) ToolList.SelectedItem = tool;
                _ = RenderToolAsync(tool);
            }
            catch (Exception error)
            {
                tool.Status = "Failed: " + error.Message;
                tool.StatusBrush = Ui.Brush("DangerBrush");
            }
        }
    }

    private static bool IsCutOut(string photo)
    {
        if (!photo.EndsWith(".png", StringComparison.OrdinalIgnoreCase) && !photo.EndsWith(".webp", StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            var frame = BitmapDecoder.Create(new Uri(photo), BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
            var image = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
            var pixels = new byte[image.PixelWidth * 4];
            image.CopyPixels(new Int32Rect(0, 0, image.PixelWidth, 1), pixels, image.PixelWidth * 4, 0);   // the top row
            return pixels.Where((_, i) => i % 4 == 3).Count(a => a < 128) > image.PixelWidth / 2;
        }
        catch (Exception) { return false; }
    }

    // ------------------------------------------------------------------ Icon look
    /// <summary>The picture a tool gives the card: its cut-out, or that cut-out with the Icon look when the option is on.</summary>
    private string? Cut(ToolResult? tool) => tool == null ? null : IconCheck.IsChecked == true && tool.IconCut != null ? tool.IconCut : tool.Cut;

    private async Task EnsureIconAsync(ToolResult tool)
    {
        if (tool.Cut == null || tool.IconCut != null) return;
        try { tool.IconCut = (await Backend.Instance.CallAsync("iconlook", new JsonObject { ["cut"] = tool.Cut })).S("cut"); }
        catch (Exception error) { tool.Status = "Icon look failed: " + error.Message; tool.StatusBrush = Ui.Brush("DangerBrush"); }
    }

    private async void Icon_Changed(object sender, RoutedEventArgs e)
    {
        if (IconCheck.IsChecked == true)
            foreach (var tool in _tools.Where(t => t.Cut != null).OrderBy(t => t != _tool)) await EnsureIconAsync(tool);
        foreach (var tool in _tools.Where(t => t.Cut != null)) tool.CutImage = Ui.Load(Cut(tool));
        Render();
        RenderTools();
    }

    private void Tool_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (ToolList.SelectedItem is not ToolResult { Cut: not null } tool)
        {
            if (ToolList.SelectedItem is ToolResult) ToolList.SelectedItem = _tool;   // still working: keep the current one
            return;
        }
        _tool = tool;
        _autoPlace = (double[])tool.Place!.Clone();
        _place = (double[])tool.Place.Clone();
        _updating = true;
        ZoomSlider.Value = 1;
        _updating = false;
        Render();
    }

    // ------------------------------------------------------------------ design, player, club, rating, position
    private void DesignSearch_Changed(object sender, TextChangedEventArgs e)
    {
        var q = DesignSearch.Text.Trim().ToLowerInvariant();
        var selected = DesignList.SelectedItem;
        DesignList.ItemsSource = q.Length == 0 ? _designs : _designs.Where(d => d.Name.ToLowerInvariant().Contains(q) || d.Flag.ToString() == q).ToList();
        if (selected != null && ((IEnumerable<DesignItem>)DesignList.ItemsSource).Contains(selected)) DesignList.SelectedItem = selected;
    }

    private void Design_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (DesignList.SelectedItem is DesignItem d) DesignName.Text = d.Name;
        Render();
        RenderTools();
    }

    private DesignItem? Design => DesignList.SelectedItem as DesignItem ?? _designs.FirstOrDefault(d => d.Name == DesignName.Text);

    private async Task PickPlayerAsync(string rid)
    {
        try
        {
            var p = await Backend.Instance.CallAsync("player", new JsonObject { ["rid"] = rid });
            _rid = rid;
            PlayerInfo.Text = $"✓  {p.S("name")}  ·  {p.S("rating")} {p.S("position")}  ·  {p["club"]?.S("name") ?? "no club"}  ·  {p.S("nation")}";
            PlayerInfo.Foreground = Ui.Brush("SuccessBrush");
            if (p["club"] is JsonObject club)
            {
                _club = club.DeepClone().AsObject();
                ClubBox.SetText(club.S("name"));
            }
            _updating = true;
            PositionBox.SelectedItem = p.S("position");
            _rating = Math.Max((int)p.L("rating"), 90);
            RatingBox.Text = _rating.ToString();
            _updating = false;
            await StatsAsync(new JsonObject { ["op"] = "reset" });
            RenderTools();
        }
        catch (Exception error) { Ui.Error(error.Message); }
    }

    private void Position_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_updating || _rid == null) { Render(); return; }
        var keeperChanged = (e.RemovedItems.Count > 0 && (string)e.RemovedItems[0]! == "GK") != (PositionBox.SelectedItem as string == "GK");
        if (keeperChanged) _ = StatsAsync(new JsonObject { ["op"] = "reset" });
        else Render();
    }

    private void RatingDown_Click(object sender, RoutedEventArgs e) => SetRating(_rating - 1);
    private void RatingUp_Click(object sender, RoutedEventArgs e) => SetRating(_rating + 1);
    private void Rating_KeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) Rating_Commit(sender, e); }
    private void Rating_Commit(object sender, RoutedEventArgs e)
    {
        if (int.TryParse(RatingBox.Text, out var r)) SetRating(r);
        else RatingBox.Text = _rating.ToString();
    }

    private void SetRating(int rating)
    {
        rating = Math.Clamp(rating, 40, 99);
        RatingBox.Text = rating.ToString();
        if (rating == _rating) return;
        var previous = _rating;
        _rating = rating;
        if (_rid != null) _ = StatsAsync(new JsonObject { ["op"] = "rating", ["previous"] = previous });
        else Render();
    }

    // ------------------------------------------------------------------ stats
    private async Task StatsAsync(JsonObject change)
    {
        if (_rid == null) return;
        change["rid"] = _rid;
        change["rating"] = _rating;
        change["position"] = PositionBox.SelectedItem as string ?? "ST";
        change["attrs"] = new JsonObject(_attrs.Select(a => KeyValuePair.Create(a.Key, (JsonNode?)a.Value)));
        try
        {
            var r = await Backend.Instance.CallAsync("stats", change);
            _attrs = r["attrs"]!.AsObject().ToDictionary(a => a.Key, a => (int)a.Value!.GetValue<double>());
            var faces = r["faces"]!.AsArray();
            var labels = r["labels"]!.AsArray();
            _groups = r["groups"]!.AsArray();
            _updating = true;
            for (var i = 0; i < 6; i++)
            {
                _faceBoxes[i].Text = faces[i]!.ToString();
                _faceLabels[i].Text = labels[i]!.ToString();
            }
            _updating = false;
            if (AdvancedCheck.IsChecked == true) BuildAttributes();
            Render();
        }
        catch (Exception error) { Ui.Error(error.Message); }
    }

    private void FaceCommit(int n)
    {
        if (_updating || _rid == null || !int.TryParse(_faceBoxes[n].Text, out var target)) return;
        _ = StatsAsync(new JsonObject { ["op"] = "face", ["n"] = n, ["target"] = Math.Clamp(target, 1, 99) });
    }

    private void Advanced_Changed(object sender, RoutedEventArgs e)
    {
        AttrPanel.Visibility = AdvancedCheck.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (AdvancedCheck.IsChecked == true) BuildAttributes();
    }

    private void BuildAttributes()
    {
        if (_groups == null) return;
        AttrPanel.Children.Clear();
        _attrBoxes.Clear();
        foreach (var group in _groups)
        {
            var column = new StackPanel { Width = 176, Margin = new Thickness(0, 0, 8, 12) };
            column.Children.Add(new TextBlock { Text = group.S("label").ToUpperInvariant(), Style = (Style)FindResource("EyebrowTextStyle"), Margin = new Thickness(0, 0, 0, 6) });
            foreach (var key in group!["keys"]!.AsArray().Select(k => k!.ToString()))
            {
                var box = new TextBox { Style = (Style)FindResource("AttrBoxStyle"), Text = _attrs.GetValueOrDefault(key).ToString() };
                box.LostFocus += (_, _) => AttrCommit(key, box);
                box.KeyDown += (_, e) => { if (e.Key == Key.Enter) AttrCommit(key, box); };
                var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
                row.Children.Add(box);
                row.Children.Add(new TextBlock { Text = Pretty(key), FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) });
                column.Children.Add(row);
                _attrBoxes[key] = box;
                System.Windows.Automation.AutomationProperties.SetAutomationId(box, "Attr_" + key);
            }
            AttrPanel.Children.Add(column);
        }
    }

    private static string Pretty(string key)
    {
        var text = string.Concat(key.Select((c, i) => i > 0 && char.IsUpper(c) ? " " + c : c.ToString()));
        text = text.StartsWith("gk ", StringComparison.OrdinalIgnoreCase) ? "GK " + text[3..] : text;
        return char.ToUpperInvariant(text[0]) + text[1..];
    }

    private void AttrCommit(string key, TextBox box)
    {
        if (_updating || !int.TryParse(box.Text, out var value) || value == _attrs.GetValueOrDefault(key)) return;
        _ = StatsAsync(new JsonObject { ["op"] = "attr", ["key"] = key, ["value"] = Math.Clamp(value, 1, 99) });
    }

    private void ResetStats_Click(object sender, RoutedEventArgs e) => _ = StatsAsync(new JsonObject { ["op"] = "reset" });

    // ------------------------------------------------------------------ the card
    private JsonObject CardRequest(string? cut, double[]? place)
    {
        var request = new JsonObject
        {
            ["flag"] = Design?.Flag ?? 100, ["rid"] = _rid, ["rating"] = _rating, ["position"] = PositionBox.SelectedItem as string ?? "ST",
            ["team"] = _club?["team"]?.DeepClone(), ["attrs"] = new JsonObject(_attrs.Select(a => KeyValuePair.Create(a.Key, (JsonNode?)a.Value))),
            ["fade"] = _tool?.Fade ?? true,
        };
        if (_editName != null) request["name"] = _editName;
        if (cut != null && place != null)
        {
            request["cut"] = cut;
            request["place"] = new JsonArray(place.Select(v => (JsonNode?)v).ToArray());
        }
        return request;
    }

    /// <summary>Renders the card; while one render runs, changes are collected into the next.</summary>
    private async void Render()
    {
        if (Design == null || !IsLoaded && _designs.Count == 0) return;
        if (_rendering) { _dirty = true; return; }
        _rendering = true;
        try
        {
            do
            {
                _dirty = false;
                var r = await Backend.Instance.CallAsync("render", CardRequest(Cut(_tool), _place));
                var old = _lastCard;
                _lastCard = r.S("card");
                CardImage.Source = Ui.Load(_lastCard);
                _headScale = r["headScale"]!.GetValue<double>();
                _renderedWidth = r["width"]!.GetValue<double>();
                CardEmpty.Visibility = Visibility.Collapsed;
                if (old != null) TryDelete(old);
            } while (_dirty);
        }
        catch (Exception error)
        {
            CardEmpty.Visibility = Visibility.Visible;
            CardEmptyText.Text = "Preview failed: " + error.Message;
        }
        finally
        {
            _rendering = false;
            if (_toolsDirty) PumpTools();
        }
    }

    private bool _toolsDirty, _toolsBusy;

    /// <summary>The tools' small cards follow the big one, one at a time and only while the big card is not rendering.</summary>
    private void RenderTools()
    {
        _toolsDirty = true;
        PumpTools();
    }

    private async void PumpTools()
    {
        if (_toolsBusy || _rendering) return;
        _toolsBusy = true;
        try
        {
            while (_toolsDirty)
            {
                _toolsDirty = false;
                foreach (var tool in _tools.Where(t => t.Cut != null).ToList())
                {
                    if (_rendering || _dirty) { _toolsDirty = true; return; }
                    await RenderToolAsync(tool);
                }
            }
        }
        finally { _toolsBusy = false; }
    }

    private async Task RenderToolAsync(ToolResult tool)
    {
        try
        {
            var request = CardRequest(Cut(tool), tool.Place);
            request["fade"] = tool.Fade;
            var r = await Backend.Instance.CallAsync("render", request);
            tool.CardImage = Ui.Load(r.S("card"));
            TryDelete(r.S("card"));
        }
        catch (Exception) { }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    // ------------------------------------------------------------------ moving and zooming the picture
    private void Card_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_place == null) return;
        _drag = e.GetPosition(CardArea);
        CardArea.CaptureMouse();
    }

    private void Card_MouseMove(object sender, MouseEventArgs e)
    {
        if (_drag == null || _place == null || CardImage.ActualWidth < 1) return;
        var now = e.GetPosition(CardArea);
        var k = _renderedWidth / CardImage.ActualWidth * _headScale;   // template px per screen px
        _place[1] += (now.X - _drag.Value.X) * k;
        _place[2] += (now.Y - _drag.Value.Y) * k;
        _drag = now;
        Render();
    }

    private void Card_MouseUp(object sender, MouseButtonEventArgs e)
    {
        _drag = null;
        CardArea.ReleaseMouseCapture();
    }

    private void Card_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_place == null) return;
        ZoomSlider.Value = Math.Clamp(ZoomSlider.Value * (e.Delta > 0 ? 1.04 : 1 / 1.04), ZoomSlider.Minimum, ZoomSlider.Maximum);
    }

    private void Zoom_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (ZoomText == null) return;
        ZoomText.Text = $"{ZoomSlider.Value * 100:0}%";
        if (_updating || _place == null || _autoPlace == null) return;
        var old = _place[0];
        var scale = _autoPlace[0] * ZoomSlider.Value;
        // Zoom around the head's place on the card, so the face stays where it is.
        _place = [scale, ZoomX - (ZoomX - _place[1]) * scale / old, ZoomY - (ZoomY - _place[2]) * scale / old];
        Render();
    }

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        if (_autoPlace == null) return;
        _place = (double[])_autoPlace.Clone();
        _updating = true;
        ZoomSlider.Value = 1;
        _updating = false;
        ZoomText.Text = "100%";
        Render();
    }

    private void Centre_Click(object sender, RoutedEventArgs e)
    {
        if (_place == null || _tool?.CutImage == null) return;
        _place[1] = (TemplateW - _tool.CutImage.PixelWidth * _place[0]) / 2;
        Render();
    }

    private void SavePreview_Click(object sender, RoutedEventArgs e)
    {
        if (_lastCard == null || !File.Exists(_lastCard)) return;
        var dialog = new SaveFileDialog { Filter = "PNG|*.png", FileName = $"{PlayerBox.Box.Text.Trim().Replace(' ', '-')}-{_rating}.png" };
        if (dialog.ShowDialog() == true) File.Copy(_lastCard, dialog.FileName, true);
    }

    // ------------------------------------------------------------------ editing an installed card's picture
    private IEnumerable<UIElement> CardFields => [DesignSearch, PlayerBox, ClubBox, PositionBox, RatingBox, AdvancedCheck, PickCheck, DeployCheck];

    /// <summary>Opens an installed card: its current picture (move or zoom it) or a new one; Save puts the portrait on the server.</summary>
    public async Task EditCardAsync(long card)
    {
        await InitAsync();
        try
        {
            var info = await Backend.Instance.CallAsync("cardinfo", new JsonObject { ["card"] = card });
            _editCard = card;
            _editName = info.S("name");
            _editLabel = info.S("label");
            _rid = info.S("rid");
            _rating = (int)info.L("rating");
            _club = info["club"]?.DeepClone() as JsonObject;
            _attrs = info["attrs"]!.AsObject().ToDictionary(a => a.Key, a => (int)a.Value!.GetValue<double>());
            _updating = true;
            RatingBox.Text = _rating.ToString();
            PositionBox.SelectedItem = info.S("position");
            PlayerBox.SetText(_editName);
            ClubBox.SetText(_club?.S("name") ?? "");
            DesignSearch.Text = "";
            DesignList.SelectedItem = _designs.FirstOrDefault(d => d.Flag == info.L("flag"));
            _updating = false;
            foreach (var field in CardFields) field.IsEnabled = false;
            DesignList.IsHitTestVisible = false;   // locked (a disabled ListBox turns white)
            DesignList.Opacity = 0.55;
            PlayerInfo.Text = $"Editing the picture of {_editLabel} (id {card}). Its stats and design stay as they are.";
            PlayerInfo.Foreground = Ui.Brush("AccentText");
            PageTitle.Text = "Edit card picture";
            PageSub.Text = "Move or zoom the current picture, or choose a new one (the background-removal tools compare as usual). Save puts it on the server; every club that owns the card sees it.";
            EditBannerText.Text = _editLabel;
            EditBanner.Visibility = Visibility.Visible;
            AddButton.Content = "SAVE PICTURE AND SYNC";
            StageText.Text = "";
            await StatsAsync(new JsonObject { ["op"] = "show" });
            // The installed portrait as the starting point: 220 x 256, a quarter of the template.
            _pictureRun++;
            var tools = _tools.Where(t => t.Model != "current").ToList();
            foreach (var t in tools)
            {
                t.Cut = null; t.CutImage = null; t.CardImage = null;
                t.Status = "Choose a new picture to compare"; t.StatusBrush = Ui.Brush("SecondaryText");
            }
            var current = new ToolResult
            {
                Model = "current", Label = "Current picture", Note = "The picture the card has now", Fade = false,
                Cut = info["current"]?.ToString(), Place = [4, 0, 0], Face = true, Status = "Installed now", StatusBrush = Ui.Brush("SuccessBrush"),
            };
            if (IconCheck.IsChecked == true) await EnsureIconAsync(current);
            current.CutImage = Ui.Load(Cut(current));
            _tools = [current, .. tools];
            ToolList.ItemsSource = _tools;
            PictureText.Text = "Current picture (or choose a new one)";
            ToolList.SelectedItem = current;
            _ = RenderToolAsync(current);
        }
        catch (Exception error) { Ui.Error(error.Message); }
    }

    private void CancelEdit_Click(object sender, RoutedEventArgs e) => EndEdit();

    private void EndEdit()
    {
        _editCard = null;
        _editName = _editLabel = null;
        foreach (var field in CardFields) field.IsEnabled = true;
        DesignList.IsHitTestVisible = true;
        DesignList.Opacity = 1;
        _tools = _tools.Where(t => t.Model != "current").ToList();
        ToolList.ItemsSource = _tools;
        _tool = null;
        _place = _autoPlace = null;
        EditBanner.Visibility = Visibility.Collapsed;
        PageTitle.Text = "New card";
        PageSub.Text = "Picture, design, player and stats. The preview is the card exactly as FIFA 21 shows it; Add tests it and puts it on the server.";
        AddButton.Content = "ADD, TEST AND DEPLOY";
        PlayerInfo.Text = "The card uses this player's face, nation and stats.";
        PlayerInfo.Foreground = Ui.Brush("SecondaryText");
        Render();
    }

    private async Task SaveImageAsync()
    {
        if (_tool?.Cut == null || _place == null) { Ui.Error("Choose the picture first.", "Not ready yet"); return; }
        if (!Ui.Confirm("Save the new picture?", $"{_editLabel} gets this picture on the server (the old one is kept as a backup). Every club that owns it sees it the next time FIFA 21 starts.", "Save and sync"))
            return;
        _busy = true;
        AddButton.IsEnabled = false;
        Progress.Visibility = LogBox.Visibility = Visibility.Visible;
        Progress.Maximum = 2;
        Progress.Value = 0;
        LogBox.Clear();
        StageText.Foreground = Ui.Brush("PrimaryText");
        var spec = new JsonObject
        {
            ["card"] = _editCard, ["cut"] = Cut(_tool), ["place"] = new JsonArray(_place.Select(v => (JsonNode?)v).ToArray()), ["fade"] = _tool.Fade,
        };
        var result = await Backend.PipelineAsync("cardimage", spec, line => Dispatcher.Invoke(() =>
        {
            if (line.StartsWith("STAGE "))
            {
                var parts = line[6..].Split(' ', 2);
                Progress.Value = int.Parse(parts[0].Split('/')[0]) - 0.5;
                StageText.Text = parts[1] + "…";
            }
            LogBox.AppendText(line + Environment.NewLine);
            LogBox.ScrollToEnd();
        }));
        var ok = result["ok"]?.GetValue<bool>() == true;
        Progress.Value = ok ? 2 : Progress.Value;
        StageText.Foreground = Ui.Brush(ok ? "SuccessBrush" : "DangerBrush");
        StageText.Text = ok ? $"Saved: {_editLabel} has its new picture on the server." : "Not saved: " + result.S("error", "see the log");
        AddButton.IsEnabled = true;
        _busy = false;
        if (ok)
        {
            Ui.Info($"{_editLabel} has its new picture on the server. Players see it the next time FIFA 21 starts.", "Picture saved");
            EndEdit();
        }
        else Ui.Error(StageText.Text, "The picture was not saved");
    }

    // ------------------------------------------------------------------ add, test, deploy
    private async void Add_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (_editCard != null) { await SaveImageAsync(); return; }
        var missing = new List<string>();
        if (_tool?.Cut == null) missing.Add("choose the player's picture (1)");
        if (Design == null) missing.Add("choose a design (2)");
        if (_rid == null) missing.Add("type the player's name and pick him from the list (3)");
        if (ClubBox.Box.Text.Trim().Length > 0 && _club == null) missing.Add("pick the club from the list (3)");
        if (missing.Count > 0)
        {
            Ui.Error("First " + string.Join("; ", missing) + ".", "Not ready yet");
            return;
        }
        var deploy = DeployCheck.IsChecked == true;
        var what = $"{_rating} {PlayerBox.Box.Text.Trim()} ({PositionBox.SelectedItem}) in {Design!.Name}";
        if (!Ui.Confirm("Add this card?", $"{what}.\n\nThe card is added to the project and tested (about 5 minutes)" +
                                          (deploy ? ", then put on the Anti Revival server (the databases are backed up first)." : "."), "Add card"))
            return;
        _busy = true;
        AddButton.IsEnabled = false;
        AddButton.Content = "WORKING…";
        Progress.Visibility = LogBox.Visibility = Visibility.Visible;
        Progress.Value = 0;
        Progress.Maximum = deploy ? 4 : 2;
        LogBox.Clear();
        StageText.Foreground = Ui.Brush("PrimaryText");
        StageText.Text = "Starting…";
        var spec = CardRequest(Cut(_tool), _place);
        spec["league"] = _club?["league"]?.DeepClone();
        spec["inPick"] = PickCheck.IsChecked == true;
        spec["deploy"] = deploy;
        var result = await Backend.PipelineAsync("card", spec, line => Dispatcher.Invoke(() =>
        {
            if (line.StartsWith("STAGE "))
            {
                var parts = line[6..].Split(' ', 2);
                Progress.Value = int.Parse(parts[0].Split('/')[0]) - 0.5;
                StageText.Text = parts[1] + "…";
            }
            LogBox.AppendText(line + Environment.NewLine);
            LogBox.ScrollToEnd();
        }));
        var ok = result["ok"]?.GetValue<bool>() == true;
        Progress.Value = ok ? Progress.Maximum : Progress.Value;
        StageText.Foreground = Ui.Brush(ok ? "SuccessBrush" : "DangerBrush");
        StageText.Text = ok ? $"Done: {result.S("label")} {(result["deployed"]?.GetValue<bool>() == true ? "is live on the server" : "is in the project")}."
                            : "Not added: " + result.S("error", "see the log") + (result["resourceId"] != null ? "" : " Nothing was changed.");
        AddButton.IsEnabled = true;
        AddButton.Content = "ADD, TEST AND DEPLOY";
        _busy = false;
        if (ok) Ui.Info($"{result.S("label")} was added{(deploy ? " and is live: players get it at their next sign-in" : "")}.", "Card added");
        else Ui.Error(StageText.Text, "The card was not added");
    }
}
