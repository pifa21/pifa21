using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;

namespace AntiRevival.Tools.Pages;

/// <summary>Launcher starts (antirevival-accounts launches): the update check every launcher makes when it opens.</summary>
public partial class ActivityPage : UserControl
{
    private static readonly GridLength[] Widths = [new(1.6, GridUnitType.Star), new(1.2, GridUnitType.Star), new(1, GridUnitType.Star), new(1.4, GridUnitType.Star)];

    public ActivityPage()
    {
        InitializeComponent();
        DaysBox.ItemsSource = new[] { "Last 24 hours", "Last 7 days", "Last 30 days" };
        HeaderRow.Child = Row(Ui.Text("OPENED", "HeaderCellStyle"), Ui.Text("ACCOUNT", "HeaderCellStyle"), Ui.Text("ADDRESS", "HeaderCellStyle"), Ui.Text("", "HeaderCellStyle"));
        DaysBox.SelectedIndex = 1;
    }

    private static Grid Row(params UIElement[] cells)
    {
        var grid = new Grid();
        for (var i = 0; i < cells.Length; i++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = Widths[i] });
            Grid.SetColumn(cells[i], i);
            grid.Children.Add(cells[i]);
        }
        return grid;
    }

    private int Days => DaysBox.SelectedIndex switch { 0 => 1, 2 => 30, _ => 7 };

    private async Task LoadAsync()
    {
        RefreshButton.IsEnabled = false;
        StatusText.Text = "Reading from the server…";
        try
        {
            var data = await Remote.AccountsAsync("launches", "--days", Days.ToString());
            var rows = data["launches"]!.AsArray().Select(r => r!.AsObject()).ToList();
            Rows.Children.Clear();
            foreach (var r in rows)
            {
                var account = r.S("account");
                Rows.Children.Add(new Border
                {
                    Style = (Style)FindResource("RowStyle"),
                    Child = Row(Ui.Text(Json.When(r.S("time"))), Ui.Text(string.IsNullOrEmpty(account) ? "not played yet" : account, string.IsNullOrEmpty(account) ? "MutedCellStyle" : "CellStyle"),
                                Ui.Text(r.S("address"), "MutedCellStyle"), Ui.Text(r.S("request") == "latest" ? "Launcher opened" : "Account list loaded", "MutedCellStyle")),
                });
            }
            if (rows.Count == 0) Rows.Children.Add(new TextBlock { Text = "No launcher was opened in this time.", Margin = new Thickness(14), Foreground = Ui.Brush("SecondaryText") });
            Stats.Children.Clear();
            Stat("LAUNCHER STARTS", rows.Count.ToString());
            Stat("PLAYERS", rows.Select(r => r.S("account")).Where(a => a.Length > 0).Distinct().Count().ToString());
            Stat("ADDRESSES", rows.Select(r => r.S("address")).Distinct().Count().ToString());
            Stat("LAST OPENED", rows.Count > 0 ? Json.When(rows[0].S("time")).Split("  ·  ").Last() : "–");
            StatusText.Text = "An address that has not played FIFA 21 yet shows no account. Passwords are never shown or stored: player accounts have none.";
        }
        catch (Exception error) { StatusText.Text = "Could not read the activity: " + error.Message; }
        finally { RefreshButton.IsEnabled = true; }
    }

    private void Stat(string label, string value)
    {
        var card = new Border { Style = (Style)FindResource("CardBorderStyle"), Padding = new Thickness(16, 12, 16, 12), Margin = new Thickness(0, 0, 10, 0) };
        var panel = new StackPanel();
        panel.Children.Add(new TextBlock { Text = label, Style = (Style)FindResource("FieldLabelStyle") });
        panel.Children.Add(new TextBlock { Text = value, FontSize = 22, FontWeight = FontWeights.Bold });
        card.Child = panel;
        Stats.Children.Add(card);
    }

    private void Days_Changed(object sender, SelectionChangedEventArgs e) => _ = LoadAsync();
    private void Refresh_Click(object sender, RoutedEventArgs e) => _ = LoadAsync();
}
