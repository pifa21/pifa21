using System.Diagnostics;
using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;

namespace AntiRevival.Tools.Pages;

public sealed class GameTool
{
    public JsonObject Data { get; init; } = new();
    public string Name => Data.S("name");
    public string Icon => Data.S("icon", "\uE90F");
    public string Ready { get; set; } = "";
    public Brush ReadyBrush { get; set; } = Ui.Brush("SecondaryText");
    public override string ToString() => Name;
}

/// <summary>The FIFA 21 game tools listed in tools/fifa21-game-tools/tools.json, each run with its fields.</summary>
public partial class GameToolsPage : UserControl
{
    private static readonly string Here = Path.Combine(Paths.Root, "tools", "fifa21-game-tools");
    private static readonly string Cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AntiRevival", "tools-cache", "game-tools");
    private readonly Dictionary<string, string> _vars;
    private readonly Dictionary<string, Func<string>> _values = [];
    private GameTool? _tool;
    private bool _busy;
    private string? _lastOutput;

    public GameToolsPage()
    {
        InitializeComponent();
        _vars = new()
        {
            ["root"] = Paths.Root, ["here"] = Here, ["cache"] = Cache, ["fmt"] = FindFmt(), ["game"] = FindGame(), ["python"] = FindPython(),
        };
        var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(Here, "tools.json")))!;
        ToolList.ItemsSource = manifest["tools"]!.AsArray().Select(t =>
        {
            var tool = new GameTool { Data = t!.AsObject() };
            var missing = Missing(tool);
            tool.Ready = missing.Count == 0 ? "Ready" : "Needs " + string.Join(", ", missing.Select(Path.GetFileName));
            tool.ReadyBrush = Ui.Brush(missing.Count == 0 ? "SuccessBrush" : "WarningBrush");
            return tool;
        }).ToList();
        ToolList.SelectedIndex = 0;
    }

    private static string FindFmt() =>
        new[] { @"D:\Tools\FrostbiteModdingTool", @"C:\Tools\FrostbiteModdingTool", @"C:\Games\FrostbiteModdingTool", Path.Combine(Paths.Root, "..", "FrostbiteModdingTool") }
            .FirstOrDefault(p => Directory.Exists(Path.Combine(p, "FrostbiteModdingUI"))) ?? @"D:\Tools\FrostbiteModdingTool";

    /// <summary>FIFA 21's folder from the launcher's own settings (fifa21GamePath).</summary>
    private static string FindGame()
    {
        try
        {
            var settings = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AntiRevival", "FIFA21Online", "settings.json");
            var exe = JsonNode.Parse(File.ReadAllText(settings))?.S("fifa21GamePath");
            if (!string.IsNullOrEmpty(exe)) return Path.GetDirectoryName(exe)!;
        }
        catch (Exception) { }
        return @"C:\Program Files\EA Games\FIFA 21";
    }

    private static string FindPython()
    {
        try
        {
            var info = Proc.Info("py", ["-3.14", "-c", "import sys; print(sys.executable)"]);
            using var p = Process.Start(info)!;
            var path = p.StandardOutput.ReadToEnd().Trim();
            p.WaitForExit();
            if (File.Exists(path)) return path;
        }
        catch (Exception) { }
        return "python";
    }

    private string Fill(string text) => System.Text.RegularExpressions.Regex.Replace(text, @"\{(\w+)\}", m => _vars.GetValueOrDefault(m.Groups[1].Value, m.Value));

    private List<string> Missing(GameTool tool) =>
        tool.Data["needs"]?.AsArray().Select(n => Fill(n!.ToString())).Where(p => !File.Exists(p) && !Directory.Exists(p)).ToList() ?? [];

    private void Tool_Selected(object sender, SelectionChangedEventArgs e)
    {
        if (ToolList.SelectedItem is not GameTool tool) return;
        _tool = tool;
        ToolTitle.Text = tool.Name;
        ToolDescription.Text = tool.Data.S("description");
        Needs.Children.Clear();
        foreach (var need in tool.Data["needs"]?.AsArray().Select(n => Fill(n!.ToString())) ?? [])
        {
            var ok = File.Exists(need) || Directory.Exists(need);
            Needs.Children.Add(new TextBlock
            {
                Text = (ok ? "✓  " : "✕  missing: ") + need, FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 3),
                Foreground = Ui.Brush(ok ? "SuccessBrush" : "DangerBrush"),
            });
        }
        Fields.Children.Clear();
        _values.Clear();
        foreach (var input in tool.Data["inputs"]!.AsArray().Select(i => i!.AsObject())) AddField(input);
        PreviewPanel.Visibility = Visibility.Collapsed;
        StatusText.Text = "";
        LogBox.Clear();
        _lastOutput = null;
    }

    private void AddField(JsonObject input)
    {
        var key = input.S("key");
        var type = input.S("type", "text");
        var value = Fill(input.S("default"));
        if (type == "check")
        {
            var box = new CheckBox { Content = input.S("label"), IsChecked = value == "true", Margin = new Thickness(0, 6, 0, 6) };
            _values[key] = () => box.IsChecked == true ? "true" : "";
            System.Windows.Automation.AutomationProperties.SetAutomationId(box, "Field_" + key);
            Fields.Children.Add(box);
            return;
        }
        Fields.Children.Add(new TextBlock { Text = input.S("label").ToUpperInvariant(), Style = (Style)FindResource("FieldLabelStyle"), Margin = new Thickness(0, 10, 0, 6) });
        if (type == "choice")
        {
            var combo = new ComboBox
            {
                Style = (Style)FindResource("DarkComboBoxStyle"), Height = 38,
                ItemsSource = input["options"]!.AsArray().Select(o => o!.ToString()).ToList(), SelectedItem = value,
            };
            _values[key] = () => combo.SelectedItem as string ?? "";
            System.Windows.Automation.AutomationProperties.SetAutomationId(combo, "Field_" + key);
            Fields.Children.Add(combo);
            return;
        }
        var text = new TextBox { Style = (Style)FindResource("FieldTextBoxStyle"), Text = value };
        _values[key] = () => text.Text.Trim();
        System.Windows.Automation.AutomationProperties.SetAutomationId(text, "Field_" + key);
        if (type is "file" or "folder")
        {
            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var browse = new Button { Content = "Browse…", Style = (Style)FindResource("SettingsButtonStyle"), Height = 38, Margin = new Thickness(8, 0, 0, 0) };
            browse.Click += (_, _) =>
            {
                if (type == "file")
                {
                    var dialog = new OpenFileDialog { Filter = input.S("filter", "All files|*.*") };
                    if (dialog.ShowDialog() == true) text.Text = dialog.FileName;
                }
                else
                {
                    var dialog = new OpenFolderDialog { InitialDirectory = Directory.Exists(text.Text) ? text.Text : null };
                    if (dialog.ShowDialog() == true) text.Text = dialog.FolderName;
                }
            };
            Grid.SetColumn(browse, 1);
            row.Children.Add(text);
            row.Children.Add(browse);
            Fields.Children.Add(row);
        }
        else Fields.Children.Add(text);
    }

    /// <summary>The command with every {name} filled; a nested list is dropped when one of its names is empty.</summary>
    private List<string> Command(Dictionary<string, string> values)
    {
        string Resolve(string token) => System.Text.RegularExpressions.Regex.Replace(token, @"\{(\w+)\}",
            m => values.TryGetValue(m.Groups[1].Value, out var v) ? v : _vars.GetValueOrDefault(m.Groups[1].Value, ""));
        var checks = _tool!.Data["inputs"]!.AsArray().Where(i => i!.S("type") == "check").Select(i => "{" + i!.S("key") + "}").ToHashSet();
        var args = new List<string>();
        foreach (var part in _tool.Data["command"]!.AsArray())
        {
            if (part is JsonArray group)
            {
                var tokens = group.Select(t => t!.ToString()).ToList();
                if (tokens.Any(t => System.Text.RegularExpressions.Regex.Matches(t, @"\{(\w+)\}").Any(m => values.ContainsKey(m.Groups[1].Value) && values[m.Groups[1].Value].Length == 0)))
                    continue;
                args.AddRange(tokens.Where(t => !checks.Contains(t)).Select(Resolve));
            }
            else args.Add(Resolve(part!.ToString()));
        }
        return args;
    }

    private async void Run_Click(object sender, RoutedEventArgs e)
    {
        if (_tool == null || _busy) return;
        var values = _values.ToDictionary(v => v.Key, v => v.Value());
        var required = _tool.Data["inputs"]!.AsArray().Where(i => i!.S("type") is "file" or "folder" && !i!.S("label").Contains("optional", StringComparison.OrdinalIgnoreCase)
                                                                 && _tool.Data["command"]!.AsArray().Any(c => c is JsonValue && c.ToString().Contains("{" + i!.S("key") + "}")))
                                                       .Where(i => values[i!.S("key")].Length == 0).Select(i => i!.S("label")).ToList();
        if (required.Count > 0) { Ui.Error("Fill in: " + string.Join(", ", required) + ".", "Not ready yet"); return; }
        if (Missing(_tool) is { Count: > 0 } missing) { Ui.Error("This tool needs:\n" + string.Join("\n", missing), "Not ready yet"); return; }
        foreach (var folder in values.Where(v => v.Key is "out" or "output" && v.Value.Length > 0 && !Path.HasExtension(v.Value)))
            Directory.CreateDirectory(folder.Value);
        Directory.CreateDirectory(Cache);
        var command = Command(values);
        _lastOutput = values.GetValueOrDefault("out") ?? values.GetValueOrDefault("output") ?? values.GetValueOrDefault("folder");
        _busy = true;
        RunButton.IsEnabled = false;
        RunButton.Content = "RUNNING…";
        LogBox.Clear();
        StatusText.Foreground = Ui.Brush("SecondaryText");
        StatusText.Text = "Running…";
        LogBox.AppendText("> " + string.Join(" ", command.Select(a => a.Contains(' ') ? $"\"{a}\"" : a)) + Environment.NewLine);
        string? last = null;
        int code;
        try
        {
            code = await Proc.StreamAsync(command[0], command.Skip(1), line => Dispatcher.Invoke(() =>
            {
                if (line.TrimStart().StartsWith('{')) last = line.Trim();
                LogBox.AppendText(line + Environment.NewLine);
                LogBox.ScrollToEnd();
            }), Here);
        }
        catch (Exception error) { code = -1; LogBox.AppendText(error.Message + Environment.NewLine); }
        _busy = false;
        RunButton.IsEnabled = true;
        RunButton.Content = "RUN";
        StatusText.Foreground = Ui.Brush(code == 0 ? "SuccessBrush" : "DangerBrush");
        StatusText.Text = code == 0 ? "Done." : $"Failed (exit code {code}): see the log.";
        if (code == 0 && _tool.Data.S("output") == "json" && last != null)
        {
            try
            {
                var result = JsonNode.Parse(last)!;
                PreviewImage.Source = Ui.Load(result.S("preview"));
                PreviewPanel.Visibility = PreviewImage.Source != null ? Visibility.Visible : Visibility.Collapsed;
                StatusText.Text = $"Done: {result.S("dds")}";
                _lastOutput = Path.GetDirectoryName(result.S("dds"));
            }
            catch (Exception) { }
        }
    }

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        var folder = _lastOutput ?? Cache;
        if (File.Exists(folder)) folder = Path.GetDirectoryName(folder)!;
        Directory.CreateDirectory(folder);
        Process.Start("explorer.exe", $"\"{folder}\"");
    }
}
