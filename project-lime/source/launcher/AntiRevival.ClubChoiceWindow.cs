using System.Globalization;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AntiRevival.Launcher;

/// <summary>
/// Asks which copy of an account's club stays the player's main club when the host's copy and theirs are different
/// (portable clubs, 3.0.2). Both copies are shown side by side; the one played most recently is marked. The copy not chosen
/// is never deleted: it is kept as a backup.
/// </summary>
internal sealed class ClubChoiceWindow : Window
{
    private ClubChoice choice = ClubChoice.Cancel;

    public static ClubChoice Ask(Window owner, ClubConflict conflict)
    {
        var window = new ClubChoiceWindow(conflict) { Owner = owner };
        window.ShowDialog();
        return window.choice;
    }

    private static long Number(JsonObject summary, string key) => Fifa21OnlineManager.JsonNumber(summary[key]) ?? 0;

    private static long? LastActivity(JsonObject summary) => Fifa21OnlineManager.JsonNumber(summary["lastActivity"]) is { } seconds && seconds > 0 ? seconds : null;

    private ClubChoiceWindow(ClubConflict conflict)
    {
        Title = $"Choose your main club — {conflict.Account}";
        Width = 760;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        Background = new SolidColorBrush(Color.FromRgb(17, 17, 20));
        Foreground = Brushes.White;

        long? mineLast = LastActivity(conflict.Mine), hostLast = LastActivity(conflict.Host);
        bool recommendMine = (mineLast ?? 0) >= (hostLast ?? 0);

        var root = new StackPanel { Margin = new Thickness(24) };
        root.Children.Add(new TextBlock { Text = "ONE ACCOUNT, ONE MAIN CLUB", FontSize = 11, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(Color.FromRgb(167, 139, 250)) });
        root.Children.Add(new TextBlock
        {
            Text = $"There are two different '{conflict.Account}' clubs. Choose the one that stays your main club everywhere (when you host and when you join).",
            FontSize = 15, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0),
        });
        root.Children.Add(new TextBlock
        {
            Text = conflict.Message + " The other copy is not deleted: it is kept as a backup.",
            FontSize = 12, Foreground = new SolidColorBrush(Color.FromRgb(160, 160, 170)), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 14),
        });
        var cards = new Grid();
        cards.ColumnDefinitions.Add(new ColumnDefinition());
        cards.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
        cards.ColumnDefinitions.Add(new ColumnDefinition());
        var mineCard = Card("SAVED ON THIS PC", conflict.MineSavedAt is { } saved ? $"your main club, saved {saved.LocalDateTime:g}" : "your main club", conflict.Mine, recommendMine, ClubChoice.Mine);
        var hostCard = Card(conflict.HostLabel.ToUpperInvariant(), "the copy this host has", conflict.Host, !recommendMine, ClubChoice.Host);
        Grid.SetColumn(hostCard, 2);
        cards.Children.Add(mineCard);
        cards.Children.Add(hostCard);
        root.Children.Add(cards);
        var cancel = new Button
        {
            Content = "Cancel (change nothing)", Height = 34, Padding = new Thickness(14, 0, 14, 0), Margin = new Thickness(0, 16, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Right, Background = new SolidColorBrush(Color.FromRgb(39, 39, 45)), Foreground = Brushes.White,
        };
        cancel.Click += (_, _) => { choice = ClubChoice.Cancel; Close(); };
        root.Children.Add(cancel);
        Content = root;
    }

    private Border Card(string title, string subtitle, JsonObject summary, bool recommended, ClubChoice pick)
    {
        var panel = new StackPanel();
        panel.Children.Add(new TextBlock { Text = title, FontSize = 11, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(Color.FromRgb(167, 139, 250)) });
        panel.Children.Add(new TextBlock { Text = subtitle, FontSize = 11, Foreground = new SolidColorBrush(Color.FromRgb(160, 160, 170)), Margin = new Thickness(0, 2, 0, 10) });
        void Line(string label, string value)
        {
            var row = new Grid { Margin = new Thickness(0, 3, 0, 0) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(120) });
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.Children.Add(new TextBlock { Text = label, FontSize = 12, Foreground = new SolidColorBrush(Color.FromRgb(160, 160, 170)) });
            var text = new TextBlock { Text = value, FontSize = 13, FontWeight = FontWeights.SemiBold };
            Grid.SetColumn(text, 1);
            row.Children.Add(text);
            panel.Children.Add(row);
        }
        Line("Coins", Number(summary, "coins").ToString("N0", CultureInfo.CurrentCulture));
        Line("Players", Number(summary, "players").ToString(CultureInfo.CurrentCulture));
        Line("All items", Number(summary, "items").ToString(CultureInfo.CurrentCulture));
        Line("Unopened packs", Number(summary, "unopenedPacks").ToString(CultureInfo.CurrentCulture));
        Line("Matches", $"{Number(summary, "matches")} recorded · record {Number(summary, "won")}-{Number(summary, "drawn")}-{Number(summary, "lost")}");
        Line("Last played", LastActivity(summary) is { } seconds ? DateTimeOffset.FromUnixTimeSeconds(seconds).LocalDateTime.ToString("g", CultureInfo.CurrentCulture) : "unknown");
        if (recommended)
            panel.Children.Add(new TextBlock { Text = "★ Played most recently", Margin = new Thickness(0, 10, 0, 0), FontSize = 12, FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(74, 222, 128)) });
        var button = new Button
        {
            Content = "Keep this one as my main club", Height = 38, Margin = new Thickness(0, 12, 0, 0), FontWeight = FontWeights.SemiBold,
            Background = recommended ? new SolidColorBrush(Color.FromRgb(109, 40, 217)) : new SolidColorBrush(Color.FromRgb(39, 39, 45)), Foreground = Brushes.White,
        };
        button.Click += (_, _) => { choice = pick; Close(); };
        panel.Children.Add(button);
        return new Border
        {
            Child = panel, Padding = new Thickness(16), CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(recommended ? 2 : 1),
            Background = new SolidColorBrush(Color.FromRgb(24, 24, 28)),
            BorderBrush = recommended ? new SolidColorBrush(Color.FromRgb(155, 92, 224)) : new SolidColorBrush(Color.FromRgb(42, 42, 48)),
        };
    }
}
