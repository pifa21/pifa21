using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace AntiRevival.Tools;

public static class Ui
{
    /// <summary>A picture read into memory (the file can be replaced or deleted afterwards).</summary>
    public static BitmapImage? Load(string? path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = new MemoryStream(File.ReadAllBytes(path));
        image.EndInit();
        image.Freeze();
        return image;
    }

    /// <summary>The checkerboard behind cut-outs, so the removed background shows.</summary>
    public static readonly Brush Checker = MakeChecker();

    private static Brush MakeChecker()
    {
        var group = new DrawingGroup();
        group.Children.Add(new GeometryDrawing(new SolidColorBrush(Color.FromRgb(0x1C, 0x1C, 0x22)), null, new RectangleGeometry(new Rect(0, 0, 16, 16))));
        var dark = new SolidColorBrush(Color.FromRgb(0x26, 0x26, 0x2E));
        group.Children.Add(new GeometryDrawing(dark, null, new RectangleGeometry(new Rect(0, 0, 8, 8))));
        group.Children.Add(new GeometryDrawing(dark, null, new RectangleGeometry(new Rect(8, 8, 8, 8))));
        var brush = new DrawingBrush(group) { TileMode = TileMode.Tile, Viewport = new Rect(0, 0, 16, 16), ViewportUnits = BrushMappingMode.Absolute };
        brush.Freeze();
        return brush;
    }

    public static Brush Brush(string key) => (Brush)Application.Current.FindResource(key);

    public static void Info(string message, string title = "Anti Revival Tools") => Dialog.Show(title, message, "OK");
    public static void Error(string message, string title = "Something went wrong") => Dialog.Show(title, message, "OK", danger: true);
    public static bool Confirm(string title, string message, string yes = "Continue", bool danger = false) =>
        Dialog.Show(title, message, yes, "Cancel", danger) == true;
    public static string? Ask(string title, string message, string initial = "", string yes = "Save") =>
        Dialog.AskText(title, message, initial, yes);

    public static TextBlock Text(string text, string style = "CellStyle") =>
        new() { Text = text, Style = (Style)Application.Current.FindResource(style) };
}

/// <summary>The app's own dialog: the launcher's look instead of the Windows message box.</summary>
public sealed class Dialog : Window
{
    private readonly TextBox? _input;

    private Dialog(string title, string message, string yes, string? no, bool danger, string? initial)
    {
        Owner = Application.Current.MainWindow;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        FontFamily = new FontFamily("Segoe UI");
        Foreground = Ui.Brush("PrimaryText");
        var panel = new StackPanel { Width = 440 };
        panel.Children.Add(new TextBlock { Text = title, FontSize = 16, FontWeight = FontWeights.Bold, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(new TextBlock { Text = message, FontSize = 12.5, Foreground = Ui.Brush("SecondaryText"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0), LineHeight = 19 });
        if (initial != null)
        {
            _input = new TextBox { Text = initial, Style = (Style)FindResource("FieldTextBoxStyle"), Margin = new Thickness(0, 14, 0, 0) };
            _input.KeyDown += (_, e) => { if (e.Key == Key.Enter) Close(true); };
            panel.Children.Add(_input);
        }
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 20, 0, 0) };
        if (no != null)
        {
            var cancel = new Button { Content = no, Style = (Style)FindResource("SettingsButtonStyle"), Height = 38, MinWidth = 96, IsCancel = true };
            cancel.Click += (_, _) => Close(false);
            buttons.Children.Add(cancel);
        }
        var ok = new Button { Content = yes, Style = (Style)FindResource(danger && no != null ? "DangerButtonStyle" : "ActionButtonStyle"), Height = 38, MinWidth = 110, Margin = new Thickness(8, 0, 0, 0), IsDefault = true };
        ok.Click += (_, _) => Close(true);
        buttons.Children.Add(ok);
        panel.Children.Add(buttons);
        Content = new Border
        {
            Child = panel, Padding = new Thickness(24, 20, 24, 20), CornerRadius = new CornerRadius(14), Margin = new Thickness(16),
            Background = Ui.Brush("PanelRaised"), BorderBrush = danger ? Ui.Brush("DangerBrush") : Ui.Brush("SubtleBorder"), BorderThickness = new Thickness(1),
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 24, ShadowDepth = 4, Opacity = 0.5 },
        };
        MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed) DragMove(); };
        Loaded += (_, _) => { _input?.Focus(); _input?.SelectAll(); };
    }

    private void Close(bool result)
    {
        DialogResult = result;
        Close();
    }

    public static bool? Show(string title, string message, string yes, string? no = null, bool danger = false) =>
        new Dialog(title, message, yes, no, danger, null).ShowDialog();

    public static string? AskText(string title, string message, string initial, string yes)
    {
        var dialog = new Dialog(title, message, yes, "Cancel", false, initial);
        return dialog.ShowDialog() == true ? dialog._input!.Text.Trim() : null;
    }
}

public sealed record Suggestion(string Label, string Detail, object Value);

/// <summary>A text box that lists matches under itself as you type: click one, or use the arrow keys and Enter.</summary>
public sealed class SuggestBox : Grid
{
    public readonly TextBox Box;
    private readonly Popup _popup;
    private readonly ListBox _list;
    private readonly DispatcherTimer _timer;
    private bool _silent, _moving;
    private int _query;
    private bool _refreshing;
    public Func<string, Task<List<Suggestion>>>? Source { get; set; }
    public event Action<Suggestion>? Picked;
    public event Action? Edited;

    public SuggestBox()
    {
        Box = new TextBox { Style = (Style)Application.Current.FindResource("FieldTextBoxStyle") };
        _list = new ListBox
        {
            Background = Brushes.Transparent, BorderThickness = new Thickness(0), MaxHeight = 320,
            ItemContainerStyle = (Style)Application.Current.FindResource("SuggestItemStyle"), ItemTemplate = Template(),
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(_list, ScrollBarVisibility.Disabled);
        _popup = new Popup
        {
            PlacementTarget = Box, Placement = PlacementMode.Bottom, AllowsTransparency = true, StaysOpen = false,
            Child = new Border
            {
                Child = _list, Margin = new Thickness(0, 4, 0, 0), CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1),
                Background = Ui.Brush("ThemeBrush_FF17171B_Background"), BorderBrush = Ui.Brush("ThemeBrush_FF34343C_BorderBrush"),
            },
        };
        Children.Add(Box);
        Children.Add(_popup);
        Loaded += (_, _) => System.Windows.Automation.AutomationProperties.SetAutomationId(Box, Name + "Text");
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(140) };
        _timer.Tick += async (_, _) => { _timer.Stop(); await RefreshAsync(); };
        Box.TextChanged += (_, _) =>
        {
            if (_silent) return;
            Edited?.Invoke();
            _timer.Stop();
            _timer.Start();
        };
        Box.PreviewKeyDown += (_, e) =>
        {
            if (!_popup.IsOpen) return;
            _moving = true;
            if (e.Key == Key.Down) { _list.SelectedIndex = Math.Min(_list.Items.Count - 1, _list.SelectedIndex + 1); _list.ScrollIntoView(_list.SelectedItem); e.Handled = true; }
            else if (e.Key == Key.Up) { _list.SelectedIndex = Math.Max(0, _list.SelectedIndex - 1); _list.ScrollIntoView(_list.SelectedItem); e.Handled = true; }
            else if (e.Key is Key.Enter or Key.Tab) { Pick(); e.Handled = e.Key == Key.Enter; }
            else if (e.Key == Key.Escape) { _popup.IsOpen = false; e.Handled = true; }
            _moving = false;
        };
        // A row chosen by mouse (or accessibility tools) picks it; arrow keys only move the highlight.
        _list.SelectionChanged += (_, _) => { if (!_moving && _popup.IsOpen && _list.SelectedItem != null && Mouse.LeftButton == MouseButtonState.Released && !_refreshing) Pick(); };
        _list.PreviewMouseLeftButtonUp += (_, e) =>
        {
            if (ItemsControl.ContainerFromElement(_list, (DependencyObject)e.OriginalSource) is ListBoxItem item)
            {
                _list.SelectedItem = item.DataContext;
                Pick();
            }
        };
    }

    private static DataTemplate Template()
    {
        var panel = new FrameworkElementFactory(typeof(StackPanel));
        var label = new FrameworkElementFactory(typeof(TextBlock));
        label.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(Suggestion.Label)));
        label.SetValue(TextBlock.FontSizeProperty, 13.0);
        label.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
        label.SetValue(TextBlock.ForegroundProperty, Ui.Brush("PrimaryText"));
        var detail = new FrameworkElementFactory(typeof(TextBlock));
        detail.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(Suggestion.Detail)));
        detail.SetValue(TextBlock.FontSizeProperty, 11.0);
        detail.SetValue(TextBlock.ForegroundProperty, Ui.Brush("SecondaryText"));
        panel.AppendChild(label);
        panel.AppendChild(detail);
        return new DataTemplate { VisualTree = panel };
    }

    private async Task RefreshAsync()
    {
        if (Source == null) return;
        var id = ++_query;
        var text = Box.Text.Trim();
        List<Suggestion> rows;
        try { rows = text.Length == 0 ? [] : await Source(text); }
        catch (Exception) { rows = []; }
        if (id != _query) return;   // a newer query is on its way
        _refreshing = true;
        _list.ItemsSource = rows;
        _list.SelectedIndex = -1;   // Enter takes the first row
        _refreshing = false;
        _popup.MinWidth = Math.Max(Box.ActualWidth, 320);
        _popup.IsOpen = rows.Count > 0 && Box.IsKeyboardFocusWithin;
    }

    private void Pick()
    {
        if ((_list.SelectedItem ?? (_list.Items.Count > 0 ? _list.Items[0] : null)) is not Suggestion s) return;
        _popup.IsOpen = false;
        SetText(s.Label);
        Picked?.Invoke(s);
    }

    public void SetText(string text)
    {
        _silent = true;
        Box.Text = text;
        Box.CaretIndex = text.Length;
        _silent = false;
    }
}
