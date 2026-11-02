using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Microsoft.Win32;

namespace AntiRevival.Tools.Pages;

public partial class DesignsPage : UserControl
{
    private string? _image;
    private BitmapImage? _bitmap;
    private double[] _frame = [0, 0, 1, 1];   // x0, y0, x1, y1 in picture pixels
    private double _k = 1;                     // screen px per picture px
    private readonly Thumb[] _corners = new Thumb[4];
    private bool _busy, _previewing, _again;

    public DesignsPage()
    {
        InitializeComponent();
        TextColour.ItemsSource = new[] { "Automatic", "White", "Dark", "Gold" };
        TextColour.SelectedIndex = 0;
        for (var i = 0; i < 4; i++)
        {
            var n = i;
            var thumb = new Thumb { Width = 16, Height = 16, Cursor = System.Windows.Input.Cursors.SizeAll, Visibility = Visibility.Collapsed, Template = CornerTemplate() };
            thumb.DragDelta += (_, e) => MoveCorner(n, e.HorizontalChange, e.VerticalChange);
            thumb.DragCompleted += (_, _) => Preview();
            _corners[i] = thumb;
            FrameCanvas.Children.Add(thumb);
        }
    }

    private static ControlTemplate CornerTemplate()
    {
        var ellipse = new FrameworkElementFactory(typeof(Ellipse));
        ellipse.SetValue(Shape.FillProperty, Ui.Brush("Accent"));
        ellipse.SetValue(Shape.StrokeProperty, Brushes.White);
        ellipse.SetValue(Shape.StrokeThicknessProperty, 2.0);
        return new ControlTemplate(typeof(Thumb)) { VisualTree = ellipse };
    }

    private async void Choose_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "Picture of the card", Filter = "Pictures|*.png;*.jpg;*.jpeg;*.webp" };
        if (dialog.ShowDialog() != true) return;
        try
        {
            var box = await Backend.Instance.CallAsync("designbox", new JsonObject { ["image"] = dialog.FileName });
            _image = dialog.FileName;
            _bitmap = Ui.Load(_image);
            _frame = box["frame"]!.AsArray().Select(v => v!.GetValue<double>()).ToArray();
            FileText.Text = System.IO.Path.GetFileName(_image);
            if (NameBox.Text.Length == 0) NameBox.Text = "AR " + System.IO.Path.GetFileNameWithoutExtension(_image).Replace('-', ' ').Replace('_', ' ');
            DesignImage.Source = _bitmap;
            FrameEmpty.Visibility = Visibility.Collapsed;
            foreach (var c in _corners) c.Visibility = Visibility.Visible;
            Layout();
            Preview();
        }
        catch (Exception error) { Ui.Error(error.Message); }
    }

    private void FrameArea_SizeChanged(object sender, SizeChangedEventArgs e) => Layout();

    private void Layout()
    {
        if (_bitmap == null) return;
        _k = Math.Min(FrameArea.ActualWidth / _bitmap.PixelWidth, FrameArea.ActualHeight / _bitmap.PixelHeight);
        FrameCanvas.Width = DesignImage.Width = _bitmap.PixelWidth * _k;
        FrameCanvas.Height = DesignImage.Height = _bitmap.PixelHeight * _k;
        DrawFrame();
    }

    private void DrawFrame()
    {
        double x0 = Math.Min(_frame[0], _frame[2]) * _k, x1 = Math.Max(_frame[0], _frame[2]) * _k;
        double y0 = Math.Min(_frame[1], _frame[3]) * _k, y1 = Math.Max(_frame[1], _frame[3]) * _k;
        Canvas.SetLeft(FrameRect, x0);
        Canvas.SetTop(FrameRect, y0);
        FrameRect.Width = x1 - x0;
        FrameRect.Height = y1 - y0;
        var points = new[] { (_frame[0], _frame[1]), (_frame[2], _frame[1]), (_frame[0], _frame[3]), (_frame[2], _frame[3]) };
        for (var i = 0; i < 4; i++)
        {
            Canvas.SetLeft(_corners[i], points[i].Item1 * _k - 8);
            Canvas.SetTop(_corners[i], points[i].Item2 * _k - 8);
        }
    }

    private void MoveCorner(int n, double dx, double dy)
    {
        if (_bitmap == null) return;
        var xi = n is 0 or 2 ? 0 : 2;
        var yi = n is 0 or 1 ? 1 : 3;
        _frame[xi] = Math.Clamp(_frame[xi] + dx / _k, 0, _bitmap.PixelWidth);
        _frame[yi] = Math.Clamp(_frame[yi] + dy / _k, 0, _bitmap.PixelHeight);
        DrawFrame();
    }

    private void TextColour_Changed(object sender, SelectionChangedEventArgs e) => Preview();

    private string TextChoice => (TextColour.SelectedItem as string ?? "Automatic") switch
    {
        "White" => "white", "Dark" => "dark", "Gold" => "gold", _ => "auto",
    };

    private int[] Frame => [(int)Math.Min(_frame[0], _frame[2]), (int)Math.Min(_frame[1], _frame[3]), (int)Math.Max(_frame[0], _frame[2]), (int)Math.Max(_frame[1], _frame[3])];

    private async void Preview()
    {
        if (_image == null) return;
        if (_previewing) { _again = true; return; }
        _previewing = true;
        try
        {
            do
            {
                _again = false;
                PreviewText.Text = "";
                var r = await Backend.Instance.CallAsync("designpreview", new JsonObject
                {
                    ["image"] = _image, ["frame"] = new JsonArray(Frame.Select(v => (JsonNode?)v).ToArray()), ["text"] = TextChoice,
                });
                PreviewImage.Source = Ui.Load(r.S("card"));
                PreviewImage.Tag = r.S("text");
                File.Delete(r.S("card"));
            } while (_again);
        }
        catch (Exception error) { PreviewText.Text = "Preview failed: " + error.Message; }
        finally { _previewing = false; }
    }

    private async void Add_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var name = NameBox.Text.Trim();
        if (_image == null) { Ui.Error("First choose the picture of the card.", "Not ready yet"); return; }
        if (!System.Text.RegularExpressions.Regex.IsMatch(name, @"^[A-Za-z0-9' .\-]{2,30}$"))
        {
            Ui.Error("The name is 2-30 letters, digits, spaces, ' . or -.", "Check the name");
            return;
        }
        if (Frame[3] - Frame[1] < 1.15 * (Frame[2] - Frame[0]))
        {
            Ui.Error("The frame must be a card: clearly taller than wide. Drag the corners onto the card's edge.", "Check the frame");
            return;
        }
        if (!Ui.Confirm("Add this design?", $"\"{name}\" becomes a card design in FIFA 21: its art, rarity and pack reveal are made, tested (about 5 minutes) and put on the server.", "Add design"))
            return;
        _busy = true;
        AddButton.IsEnabled = false;
        Progress.Visibility = LogBox.Visibility = Visibility.Visible;
        LogBox.Clear();
        StageText.Foreground = Ui.Brush("PrimaryText");
        var spec = new JsonObject
        {
            ["image"] = _image, ["name"] = name, ["frame"] = new JsonArray(Frame.Select(v => (JsonNode?)v).ToArray()),
            ["text"] = PreviewImage.Tag as string ?? "FFFFFF",
        };
        var result = await Backend.PipelineAsync("design", spec, line => Dispatcher.Invoke(() =>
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
        Progress.Value = ok ? 3 : Progress.Value;
        StageText.Foreground = Ui.Brush(ok ? "SuccessBrush" : "DangerBrush");
        StageText.Text = ok ? $"Done: {name} is rarity {result.S("rarity")}. Restart Anti Revival Tools to use it for cards."
                            : "Not added: " + result.S("error", "see the log");
        AddButton.IsEnabled = true;
        _busy = false;
        if (ok) Ui.Info(StageText.Text, "Design added"); else Ui.Error(StageText.Text, "The design was not added");
    }
}
