using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;

namespace AntiRevival.Tools.Pages;

/// <summary>
/// The Admin Panels' owner sign-in: /etc/antirevival/panel-owner.json {name, salt, hash} (PanelAdmins.cs and admin_panel.py
/// read it at every sign-in through ANTIREVIVAL_PANEL_OWNER). The hash is made here; the password is never sent anywhere.
/// </summary>
public partial class SignInPage : UserControl
{
    private const string OwnerFile = "/etc/antirevival/panel-owner.json";
    private const int Iterations = 210_000;   // as PanelAdmins.cs and admin_panel.py

    public SignInPage()
    {
        InitializeComponent();
        Loaded += async (_, _) => await ReadAsync();
    }

    private async Task ReadAsync()
    {
        try
        {
            var name = (await Remote.RunAsync($"sudo python3 -c \"import json;print(json.load(open('{OwnerFile}'))['name'])\" 2>/dev/null || echo")).Trim();
            CurrentText.Text = name.Length > 0 ? name : "kevin (built in; no name set here yet)";
        }
        catch (Exception error) { CurrentText.Text = "Could not read it: " + error.Message; }
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        var name = NameBox.Text.Trim();
        var password = PasswordBox.Password;
        if (!Regex.IsMatch(name, "^[A-Za-z0-9_.-]{3,32}$")) { Ui.Error("The name is 3-32 letters, digits, _ . or -.", "Check the name"); return; }
        if (password.Length < 10) { Ui.Error("Use at least 10 characters.", "Password too short"); return; }
        if (password != ConfirmBox.Password) { Ui.Error("The two passwords are not the same.", "Check the password"); return; }
        if (!Ui.Confirm("Change the Admin Panel sign-in?", $"Both panels then sign in as \"{name}\" with the new password. Anyone signed in now is signed out.", "Change")) return;
        SaveButton.IsEnabled = false;
        StatusText.Foreground = Ui.Brush("SecondaryText");
        StatusText.Text = "Saving…";
        try
        {
            var salt = RandomNumberGenerator.GetBytes(16);
            var hash = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, Iterations, HashAlgorithmName.SHA256, 32);
            var record = new JsonObject { ["name"] = name, ["salt"] = Convert.ToBase64String(salt), ["hash"] = Convert.ToBase64String(hash) }.ToJsonString();
            // Written atomically, readable by the game servers' group only; the env line is added (and the servers restarted) once.
            var output = await Remote.RunAsync(
                $"set -e; sudo tee {OwnerFile}.new >/dev/null; sudo chown root:antirevival {OwnerFile}.new; sudo chmod 640 {OwnerFile}.new; sudo mv {OwnerFile}.new {OwnerFile}; " +
                "for g in 21 20; do f=/etc/antirevival/fifa$g.env; if ! sudo grep -q '^ANTIREVIVAL_PANEL_OWNER=' $f; then " +
                $"echo 'ANTIREVIVAL_PANEL_OWNER={OwnerFile}' | sudo tee -a $f >/dev/null; sudo systemctl restart ar$g-server; echo restarted ar$g-server; fi; done; echo saved",
                record);
            CryptographicOperations.ZeroMemory(hash);
            PasswordBox.Clear();
            ConfirmBox.Clear();
            StatusText.Foreground = Ui.Brush("SuccessBrush");
            StatusText.Text = output.Contains("restarted") ? "Saved. The game servers were restarted once to start using it." : "Saved. Both panels use it from the next sign-in.";
            await ReadAsync();
        }
        catch (Exception error)
        {
            StatusText.Foreground = Ui.Brush("DangerBrush");
            StatusText.Text = "Not saved: " + error.Message;
        }
        finally { SaveButton.IsEnabled = true; }
    }
}
