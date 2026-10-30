using Pifa21.SelfHost.Launcher;

namespace Pifa21.SelfHost.Gui;

/// <summary>
/// The launcher window, built for players who are not technical: one big button that always shows the next step
/// (enter the server if none was built in, find FIFA 21 when it was not found automatically, enter the invite key or
/// sign in with Discord, then Play), with the server's status above it in plain words. Everything else (another FIFA
/// folder or key, Repair after an interrupted run, the server address and the log) sits behind small links. Settings
/// are launcher.json, shared with pifa21-play. One action runs at a time; a cancelled Play still runs the pack's cleanup.
/// </summary>
internal sealed class MainForm : Form
{
    private const int ContentWidth = 440;
    private static readonly Color Accent = Color.FromArgb(0, 122, 72);
    private static readonly Color Good = Color.FromArgb(0, 128, 64);
    private static readonly Color Bad = Color.FromArgb(185, 28, 28);

    private readonly Label _status = Words(11f, FontStyle.Bold);
    private readonly Label _message = Words(10.5f, FontStyle.Regular);
    private readonly Button _primary = new()
    {
        Size = new Size(ContentWidth, 60), FlatStyle = FlatStyle.Flat, BackColor = Accent, ForeColor = Color.White,
        Font = new Font("Segoe UI", 16f, FontStyle.Bold), Margin = new Padding(0, 6, 0, 10), Cursor = Cursors.Hand,
    };
    private readonly LinkLabel _changeGame = Link("Change FIFA 21 folder");
    private readonly LinkLabel _changeKey = Link("Change invite key");
    private readonly LinkLabel _discord = Link("Sign in with Discord");
    private readonly LinkLabel _repair = Link("Repair");
    private readonly LinkLabel _cancel = Link("Cancel");
    private readonly LinkLabel _toggleDetails = Link("Show details");
    private readonly Label _server = new() { AutoSize = true, Margin = new Padding(0, 3, 6, 3) };
    private readonly LinkLabel _changeServer = Link("Change server");
    private readonly Button _copy = new() { Text = "Copy details", AutoSize = true, Margin = new Padding(0, 6, 0, 0) };
    private readonly FlowLayoutPanel _details = new()
    {
        FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, Visible = false, Margin = new Padding(0, 12, 0, 0),
    };
    private readonly TextBox _log = new()
    {
        Size = new Size(ContentWidth, 170), Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, WordWrap = true,
        Font = new Font(FontFamily.GenericMonospace, 8.5f), BackColor = SystemColors.Window, Margin = Padding.Empty,
    };
    private readonly System.Windows.Forms.Timer _poll = new() { Interval = 30_000 };

    private LauncherConfig _config = new();
    private CancellationTokenSource? _running;
    private HealthReport? _health;
    private string? _healthError;
    private string? _busy;
    private string _busyMessage = string.Empty;
    private string? _error;
    private bool _gameRunning, _discordAvailable, _refreshing, _broken, _closeWhenDone;
    private Action _next = () => { };

    public MainForm()
    {
        Text = "PIFA 21";
        Font = new Font("Segoe UI", 9.5f);
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        BackColor = SystemColors.Window;
        _primary.FlatAppearance.BorderSize = 0;

        var title = new Label { Text = "PIFA 21", AutoSize = true, Font = new Font("Segoe UI", 24f, FontStyle.Bold), Margin = new Padding(0, 0, 0, 2) };
        var links = new FlowLayoutPanel { AutoSize = true, WrapContents = true, MaximumSize = new Size(ContentWidth, 0), Margin = Padding.Empty };
        links.Controls.AddRange([_changeGame, _changeKey, _discord, _repair, _cancel, _toggleDetails]);
        var serverRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 0, 0, 6) };
        serverRow.Controls.AddRange([_server, _changeServer]);
        _details.Controls.AddRange([serverRow, _log, _copy]);
        var body = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, Padding = new Padding(24, 16, 24, 20),
        };
        body.Controls.AddRange([title, _status, _message, _primary, links, _details]);
        Controls.Add(body);
        AcceptButton = _primary;

        _primary.Click += (_, _) => _next();
        _changeGame.LinkClicked += (_, _) => ChooseGame();
        _changeKey.LinkClicked += (_, _) => UseKey();
        _discord.LinkClicked += (_, _) => SignInWithDiscord();
        _repair.LinkClicked += (_, _) => Run("Repair", "Repairing…", "Undoing the changes PIFA makes while FIFA 21 runs.", async (flow, cancel) =>
        {
            try { await flow.CleanupAsync(cancel); }
            catch (ContractException) { Log("Nothing to repair."); return; }
            Log("Repair finished.");
        });
        _cancel.LinkClicked += (_, _) => _running?.Cancel();
        _toggleDetails.LinkClicked += (_, _) =>
        {
            _details.Visible = !_details.Visible;
            _toggleDetails.Text = _details.Visible ? "Hide details" : "Show details";
        };
        _changeServer.LinkClicked += (_, _) => ChangeServer();
        _copy.Click += (_, _) =>
        {
            if (_log.TextLength > 0) Clipboard.SetText(_log.Text);
        };
        _poll.Tick += (_, _) => _ = RefreshAsync();
        FormClosing += OnClosing;
        Shown += (_, _) => Startup();
    }

    private void Startup()
    {
        try { _config = LauncherConfig.Load(); }
        catch (ContractException error)
        {
            _broken = true;
            Log(error.Message);
            _error = "PIFA's settings file is damaged. Click \"Show details\", then \"Copy details\", and send that to whoever runs the server.";
            UpdateView();
            return;
        }
        Log($"Settings: {LauncherConfig.FilePath}");
        if (_config.GamePath is null && GameLocator.Find() is { } found)
        {
            _config.GamePath = found;
            TrySave();
            Log($"Found FIFA 21 at {found}.");
        }
        if (LaunchFlow.UnderWine) Log("Running under Wine: sign in works here; start Play from linux/pifa21-play.sh, which also handles /etc/hosts.");
        UpdateView();
        _poll.Start();
        if (LaunchFlow.InterruptedRun)
        {
            // The last game did not get to its cleanup (the PC restarted, or the launcher was ended): undo it now.
            Run("Tidying up after the last game", "Tidying up…", "The last game didn't finish properly, so PIFA is tidying up first.",
                (flow, cancel) => flow.CleanupAsync(cancel));
        }
        else _ = RefreshAsync();
    }

    /// <summary>Asks the server whether it is open (and the signer whether Discord sign-in is on); silent unless it changes.</summary>
    private async Task RefreshAsync()
    {
        if (_refreshing || _broken || _config.Server is null || IsDisposed) return;
        _refreshing = true;
        try
        {
            var flow = new LaunchFlow(_config, _ => { });
            var health = await Task.Run(() => flow.StatusAsync(CancellationToken.None));
            _discordAvailable = await Task.Run(() => flow.DiscordAvailableAsync(CancellationToken.None));
            if (health.Playable != _health?.Playable) Log(health.Playable ? $"Server online ({health.Players} playing)." : $"Server closed: {health.Refusal}");
            _health = health;
            _healthError = null;
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or ContractException or UriFormatException or System.Text.Json.JsonException)
        {
            if (_healthError is null) Log($"Server check failed: {error.Message}");
            _health = null;
            _healthError = "Can't reach the PIFA server. Check your internet connection; PIFA keeps trying.";
        }
        finally
        {
            _refreshing = false;
            UpdateView();
        }
    }

    /// <summary>Shows the server's status, the next step on the big button and which small links make sense now.</summary>
    private void UpdateView()
    {
        if (IsDisposed) return;
        (_status.Text, _status.ForeColor) = _health switch
        {
            { Playable: true } open => ($"● Server online · {open.Players} playing", Good),
            { } => ("● Server closed", Bad),
            null when _healthError is not null => ("● Can't reach the server", Bad),
            _ => (_config.Server is null ? "No server set" : "Checking the server…", SystemColors.GrayText),
        };

        string label, message;
        Action next = () => { };
        if (_busy is { } busy) (label, message) = (busy, _busyMessage);
        else if (_config.Server is null) (label, message, next) = ("Enter server address", "Type the address of the PIFA server you were given.", ChangeServer);
        else if (_config.GamePath is null)
            (label, message, next) = ("Find FIFA 21", "PIFA couldn't find FIFA 21 on this PC. Click the button and choose FIFA21.exe in your FIFA 21 folder.", ChooseGame);
        else if (_config.PlayerKey is null && _discordAvailable)
            (label, message, next) = ("Sign in with Discord", "Sign in once with your Discord account: your browser opens, click Authorize, then come back here.", SignInWithDiscord);
        else if (_config.PlayerKey is null) (label, message, next) = ("Enter invite key", "Paste the invite key you were sent. You only need to do this once.", UseKey);
        else if (_health is { Playable: false } closed) (label, message, next) = ("Try again", $"The server is closed right now ({closed.Refusal}).", TryAgain);
        else if (_healthError is { } unreachable) (label, message, next) = ("Try again", unreachable, TryAgain);
        else (label, message, next) = ("Play", "Ready. Press Play and wait for FIFA 21 to open; it can take a minute.", Play);

        var idle = _busy is null && !_broken;
        _primary.Text = label;
        _primary.Enabled = idle;
        _primary.BackColor = idle ? Accent : SystemColors.ControlDark;
        _next = next;
        _message.Text = _error ?? message;
        _message.ForeColor = _error is null ? SystemColors.ControlText : Bad;

        _changeGame.Visible = idle && _config.GamePath is not null;
        _changeKey.Text = _config.PlayerKey is null ? "Use an invite key instead" : "Change invite key";
        _changeKey.Visible = idle && _config.Server is not null && (_config.PlayerKey is not null || _discordAvailable);
        _discord.Visible = idle && _discordAvailable && _config.PlayerKey is not null;
        _repair.Visible = idle && _config.Server is not null;
        _cancel.Visible = _running is not null && !_gameRunning;
        _changeServer.Enabled = idle;
        _server.Text = $"Server: {_config.Server ?? "not set"}";
    }

    private void TryAgain()
    {
        _error = null;
        _health = null;
        _healthError = null;
        UpdateView();
        _ = RefreshAsync();
    }

    private void Play()
    {
        if (LaunchFlow.UnderWine)
        {
            MessageBox.Show(this, "On Linux, start Play with linux/pifa21-play.sh: it runs this launcher inside FIFA's Wine prefix and edits /etc/hosts.",
                "PIFA 21", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        Run("Play", "Starting FIFA 21…", "Getting everything ready. The first time, PIFA downloads its files, so this can take a few minutes.", async (flow, cancel) =>
        {
            await flow.PlayAsync(wine: false, cancel);
            Log("FIFA 21 closed; cleaned up.");
        });
    }

    private void SignInWithDiscord() =>
        Run("Signing in with Discord", "Waiting for Discord…", "Your browser opened Discord. Click Authorize there, then come back here.", async (flow, cancel) =>
        {
            var signedIn = await flow.LoginAsync(DiscordSignIn.OpenBrowser, cancel);
            Log($"Signed in as {signedIn.Name ?? signedIn.DiscordId}{(signedIn.Expires is { } until ? $" until {until:yyyy-MM-dd}" : "")}.");
        });

    private void ChangeServer()
    {
        using var dialog = new InputDialog("Server address", "Type the server address you were given (it starts with https://):", _config.Server ?? string.Empty, secret: false);
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            var server = ServerApi.RequireSecure(new Uri(dialog.Value.Trim())).GetLeftPart(UriPartial.Authority);
            if (server != _config.Server)
            {
                // A key or sign-in belongs to one server's signer.
                _config.PlayerKey = null;
                _config.Account = null;
            }
            _config.Server = server;
            _config.Save();
            Log($"Server set to {server}.");
            TryAgain();
        }
        catch (Exception error) when (error is UriFormatException or ContractException or IOException)
        {
            Log($"Server not saved: {error.Message}");
            _error = "That isn't a server address. It looks like https://play.example.com.";
            UpdateView();
        }
    }

    private void ChooseGame()
    {
        using var dialog = new OpenFileDialog { Title = "Choose FIFA21.exe in your FIFA 21 folder", Filter = "FIFA 21|FIFA21.exe;FIFA21_Trial.exe", CheckFileExists = true };
        if (_config.GamePath is { } current && Path.GetDirectoryName(current) is { } folder && Directory.Exists(folder)) dialog.InitialDirectory = folder;
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            _config.GamePath = LaunchFlow.RequireGame(dialog.FileName);
            _config.Save();
            _error = null;
            Log($"Game set to {_config.GamePath}.");
        }
        catch (Exception error) when (error is ContractException or IOException)
        {
            Log($"Game not saved: {error.Message}");
            _error = "That isn't FIFA21.exe. Look in your FIFA 21 folder (often C:\\Program Files\\EA Games\\FIFA 21).";
        }
        UpdateView();
    }

    private void UseKey()
    {
        using var dialog = new InputDialog("Invite key", "Paste the invite key you were sent (it starts with a21_):", string.Empty, secret: true);
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            _config.SetPlayerKey(dialog.Value);
            _config.Save();
            _error = null;
            Log("Invite key saved.");
        }
        catch (Exception error) when (error is ContractException or IOException)
        {
            Log($"Key not saved: {error.Message}");
            _error = "That doesn't look like an invite key. It starts with a21_; copy the whole thing and try again.";
        }
        UpdateView();
    }

    /// <summary>Runs one action with the button showing what is happening; failures become a plain sentence, details go to the log.</summary>
    private async void Run(string title, string busy, string message, Func<LaunchFlow, CancellationToken, Task> action)
    {
        if (_running is not null || _broken) return;
        _running = new CancellationTokenSource();
        var cancel = _running.Token;
        (_busy, _busyMessage, _error, _gameRunning) = (busy, message, null, false);
        UpdateView();
        Log($"— {title}");
        try
        {
            var flow = new LaunchFlow(_config, Log)
            {
                GameStarted = () => Ui(() =>
                {
                    (_gameRunning, _busy, _busyMessage) = (true, "FIFA 21 is running", "Have fun! Close FIFA 21 when you're done; PIFA tidies up by itself.");
                    UpdateView();
                }),
            };
            // Off the UI thread (the pack install hashes and unzips); every UI update goes through Ui().
            await Task.Run(() => action(flow, cancel));
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            Log("Cancelled.");
        }
        catch (Exception error)
        {
            // An async void handler must not let anything escape: it would end the whole window.
            Log($"Failed ({error.GetType().Name}): {error.Message}");
            _error = Friendly(error);
        }
        finally
        {
            _running.Dispose();
            _running = null;
            (_busy, _gameRunning) = (null, false);
            if (_closeWhenDone) Close();
            else
            {
                UpdateView();
                _ = RefreshAsync();
            }
        }
    }

    private static string Friendly(Exception error) => error switch
    {
        KeyRejectedException => "Your invite key didn't work. Ask for a new one, then click \"Change invite key\".",
        HttpRequestException or OperationCanceledException => "Can't reach the PIFA server. Check your internet connection and try again.",
        LaunchRefusedException => error.Message,
        _ => "Something went wrong. Click \"Show details\", then \"Copy details\", and send that to whoever runs the server.",
    };

    private void OnClosing(object? sender, FormClosingEventArgs e)
    {
        if (_running is null) return;
        var answer = MessageBox.Show(this, "PIFA is still working. If FIFA 21 is running, PIFA tidies up when FIFA closes. Stop and close anyway?",
            "PIFA 21", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
        e.Cancel = true;
        if (answer != DialogResult.Yes) return;
        // Close after the action has wound down, so a cancelled Play still runs the pack's cleanup.
        _closeWhenDone = true;
        _running.Cancel();
    }

    private void TrySave()
    {
        try { _config.Save(); }
        catch (IOException error) { Log($"Settings not saved: {error.Message}"); }
    }

    /// <summary>Appends to the log from any thread.</summary>
    private void Log(string text) => Ui(() => _log.AppendText($"{DateTime.Now:HH:mm:ss}  {text}{Environment.NewLine}"));

    /// <summary>Runs a UI update on the UI thread; a closed window ignores late progress.</summary>
    private void Ui(Action update)
    {
        if (IsDisposed || Disposing) return;
        if (InvokeRequired) BeginInvoke(update);
        else update();
    }

    private static Label Words(float size, FontStyle style) => new()
    {
        AutoSize = true, MaximumSize = new Size(ContentWidth, 0), Font = new Font("Segoe UI", size, style), Margin = new Padding(0, 4, 0, 4),
    };

    private static LinkLabel Link(string text) => new() { Text = text, AutoSize = true, Margin = new Padding(0, 3, 14, 3), LinkBehavior = LinkBehavior.HoverUnderline };
}

/// <summary>Asks for one line: the server address, or the invite key (hidden unless the player ticks Show).</summary>
internal sealed class InputDialog : Form
{
    private readonly TextBox _value = new() { Dock = DockStyle.Top };

    public InputDialog(string title, string prompt, string value, bool secret)
    {
        Text = title;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(460, 150);
        Font = new Font("Segoe UI", 10f);
        _value.Text = value;
        _value.UseSystemPasswordChar = secret;
        var label = new Label { Text = prompt, Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(0, 0, 0, 6) };
        var ok = new Button { Text = "Save", DialogResult = DialogResult.OK, AutoSize = true };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, AutoSize = true };
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Padding = new Padding(8) };
        buttons.Controls.AddRange([cancel, ok]);
        var body = new Panel { Dock = DockStyle.Fill, Padding = new Padding(12) };
        if (secret)
        {
            var show = new CheckBox { Text = "Show", AutoSize = true, Dock = DockStyle.Top };
            show.CheckedChanged += (_, _) => _value.UseSystemPasswordChar = !show.Checked;
            body.Controls.Add(show);
        }
        body.Controls.Add(_value);
        body.Controls.Add(label);
        Controls.Add(body);
        Controls.Add(buttons);
        AcceptButton = ok;
        CancelButton = cancel;
    }

    public string Value => _value.Text;
}
