using System.Windows;
using System.Windows.Controls;

namespace AntiRevival.Tools.Pages;

/// <summary>An Admin Panel of the VPS (loopback only there) through an SSH tunnel: FIFA 21 on 18448, FIFA 20 on 18460.</summary>
public partial class PanelPage : UserControl
{
    private readonly int _port;
    private readonly string _url;

    public PanelPage(string game)
    {
        InitializeComponent();
        _port = game == "21" ? 18448 : 18460;
        _url = $"http://127.0.0.1:{_port}{(game == "21" ? "/panel/" : "/")}";
        Title.Text = $"FIFA {game} Admin Panel";
        Subtitle.Text = "Players, clubs, cards, packs, SBCs, matches and rules, live on the Anti Revival server.";
        OpenButton.Content = $"OPEN THE FIFA {game} PANEL";
        Features.Text = game == "21"
            ? "Players and clubs (coins, points, items, give packs and cards), packs and the store, SBCs and objectives, promos and cards, seasons, matches and leavers, access (block, maintenance), server settings."
            : "Accounts and clubs, packs, SBCs, objectives, promos, cards, matches and leavers, match settings (speed, day or night), access.";
    }

    private async void Open_Click(object sender, RoutedEventArgs e)
    {
        OpenButton.IsEnabled = false;
        StateText.Text = "Opening the secure tunnel…";
        try
        {
            if (await Remote.TunnelAsync(_port))
            {
                Dot.Fill = Ui.Brush("SuccessBrush");
                StateText.Text = $"Connected: {_url} (open while this app runs).";
                Remote.OpenUrl(_url);
            }
            else
            {
                Dot.Fill = Ui.Brush("DangerBrush");
                StateText.Text = $"The tunnel could not be opened: port {_port} is in use on this PC, or the server is unreachable.";
            }
        }
        catch (Exception error)
        {
            Dot.Fill = Ui.Brush("DangerBrush");
            StateText.Text = error.Message;
        }
        finally { OpenButton.IsEnabled = true; }
    }

    private void Copy_Click(object sender, RoutedEventArgs e) => Clipboard.SetText(_url);
}
