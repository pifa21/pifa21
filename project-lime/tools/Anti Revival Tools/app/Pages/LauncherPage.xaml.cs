using System.Net.Http;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;

namespace AntiRevival.Tools.Pages;

public partial class LauncherPage : UserControl
{
    private const string DownloadLink = "https://github.com/kevthedev10/project-lime/releases/tag/launcher";
    private bool _busy;

    public LauncherPage()
    {
        InitializeComponent();
        Loaded += async (_, _) => await ReadAsync();
    }

    private async Task ReadAsync()
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            var latest = JsonNode.Parse(await http.GetStringAsync($"http://{Paths.Server}/launcher/latest.json?from=tools"))!;
            LiveText.Text = "Version " + latest.S("version");
            NotesText.Text = latest.S("notes");
        }
        catch (Exception error) { LiveText.Text = "Unreachable"; NotesText.Text = error.Message; }
    }

    private void CopyLink_Click(object sender, RoutedEventArgs e) => Clipboard.SetText(DownloadLink);

    private async void Publish_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (!Ui.Confirm("Publish a launcher update?", "Every player's launcher installs it at its next start (only the changed files).", "Publish")) return;
        _busy = true;
        PublishButton.IsEnabled = false;
        Progress.Visibility = Visibility.Visible;
        LogBox.Clear();
        StageText.Foreground = Ui.Brush("PrimaryText");
        var result = await Backend.PipelineAsync("publish", new JsonObject { ["notes"] = NotesBox.Text.Trim() }, line => Dispatcher.Invoke(() =>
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
        StageText.Text = ok ? $"Published {result.S("version")}: every launcher installs it at its next start." : "Not published: " + result.S("error", "see the log");
        PublishButton.IsEnabled = true;
        _busy = false;
        await ReadAsync();
    }
}
