using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;
using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.Sde;
using EveBoardComputer.Setup;

namespace EveBoardComputer.Tray;

/// <summary>
/// The board computer window: live status and recent alerts, and every setting
/// on six pages. Changes apply immediately (Claude reads them from this engine
/// over the engine channel).
/// </summary>
internal sealed class MainWindow : Form
{
    private readonly BoardComputer _computer;
    private readonly EveSsoService _sso;
    private readonly DataSetup _setup;
    private readonly ClipboardIntel? _clipboard;
    private readonly Panel _content = new() { Dock = DockStyle.Fill, Padding = new Padding(24, 18, 24, 18) };
    private readonly FlowLayoutPanel _nav = new() { Dock = DockStyle.Left, Width = 170, FlowDirection = FlowDirection.TopDown, WrapContents = false, Padding = new Padding(0, 12, 0, 0) };
    private readonly System.Windows.Forms.Timer _refresh = new() { Interval = 2000 };
    private readonly Dictionary<string, Func<Control>> _pages = new();
    private string _page = "Status";
    private readonly string? _startPage;
    private bool _building;
    // Set while this window changes settings, so its own change doesn't rebuild the page under the user
    private bool _selfChange;
    private Panel? _header;
    private float _scaledFor;

    // Status page widgets refreshed by the timer
    private Label? _statusLine, _statusDetail;
    private ListView? _alertList;

    public static readonly string[] PageNames = ["Status", "Alerts", "Delivery", "Phone", "Voice", "Characters", "Claude", "Data"];

    public MainWindow(BoardComputer computer, EveSsoService sso, DataSetup setup, string? startPage = null, ClipboardIntel? clipboard = null)
    {
        _computer = computer;
        _sso = sso;
        _setup = setup;
        _clipboard = clipboard;
        _startPage = startPage;
        Text = "EVE Board Computer";
        // Sizes in this file are 96-DPI pixels, scaled by hand once the window knows its monitor
        // (fonts are in points and scale by themselves)
        AutoScaleMode = AutoScaleMode.None;
        StartPosition = FormStartPosition.CenterScreen;
        try { Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!); } catch (ArgumentException) { }

        _pages["Status"] = StatusPage;
        _pages["Alerts"] = AlertsPage;
        _pages["Delivery"] = DeliveryPage;
        _pages["Phone"] = PhonePage;
        _pages["Voice"] = VoicePage;
        _pages["Characters"] = CharactersPage;
        _pages["Claude"] = ClaudePage;
        _pages["Data"] = DataPage;

        Controls.Add(_content);
        Controls.Add(_nav);
        Theme.Apply(this);

        _refresh.Tick += (_, _) => RefreshStatus();
        _computer.ConfigChanged += OnConfigChanged;
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        // Now DeviceDpi is the monitor the window is on
        ClientSize = Px(new Size(820, 620));
        MinimumSize = Px(new Size(760, 580));
        CenterToScreen();
        BuildChrome();
        ShowPage(_startPage ?? (Characters().Count == 0 ? "Characters" : "Status"));
        _refresh.Start();
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        if (Math.Abs(S - _scaledFor) < 0.01f) return;
        BuildChrome();
        ShowPage(_page);
    }

    /// <summary>Header and navigation, scaled for the current monitor.</summary>
    private void BuildChrome()
    {
        SuspendLayout();
        _header?.Dispose();
        foreach (var old in _nav.Controls.Cast<Control>().ToList())
            old.Dispose();

        _header = new Panel { Dock = DockStyle.Top, Height = 64, BackColor = Theme.Panel };
        var logo = new PictureBox { Image = Icon?.ToBitmap(), SizeMode = PictureBoxSizeMode.Zoom, Size = new Size(40, 40), Location = new Point(16, 12) };
        var title = Theme.Label("EVE Board Computer", Theme.Title, Theme.Text);
        title.Location = new Point(64, 8);
        var subtitle = Theme.Label("Spoken intel, alerts and analytics for EVE Online", Theme.Small, Theme.Dim);
        subtitle.Location = new Point(66, 38);
        _header.Controls.AddRange([logo, title, subtitle]);
        Controls.Add(_header); // added last, so it docks first (top, full width)

        _nav.Width = 170;
        _nav.Padding = new Padding(0, 12, 0, 0);
        foreach (var name in _pages.Keys)
            _nav.Controls.Add(NavButton(name));
        _header.Scale(new SizeF(S, S));
        _nav.Scale(new SizeF(S, S));
        _content.Padding = Px(new Padding(24, 18, 24, 18));
        Theme.Apply(_header);
        Theme.Apply(_nav);
        _header.BackColor = Theme.Panel;
        _nav.BackColor = Theme.Back;
        _scaledFor = S;
        ResumeLayout();
    }

    /// <summary>Settings changed (by the tray menu, by Claude, or here).</summary>
    private void OnConfigChanged()
    {
        if (_selfChange || _building || IsDisposed || !IsHandleCreated) return;
        try
        {
            BeginInvoke(() =>
            {
                if (IsDisposed || _page == "Status") return;
                // Don't pull the page away from someone typing
                if (ActiveControl is TextBoxBase && ContainsFocus) return;
                ShowPage(_page);
            });
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException) { }
    }

    /// <summary>Change settings from this window without rebuilding it.</summary>
    private void Set(Action<ComputerConfig> change)
    {
        _selfChange = true;
        try { _computer.Configure(change); }
        finally { _selfChange = false; }
    }

    private IReadOnlyList<StoredCharacter> Characters() => _computer.IsDemo
        ? [new StoredCharacter(1, "Demo Pilot", "", Enumerable.Range(0, 75).Select(i => $"scope{i}").ToList(), DateTimeOffset.UtcNow)]
        : _sso.Characters;

    private string ExePath => _computer.IsDemo ? @"C:\Apps\EVE Board Computer\eve-board-computer.exe" : Environment.ProcessPath ?? "eve-board-computer.exe";

    private Button NavButton(string name) => new Button
    {
        Text = "  " + name, Name = name, Width = 160, Height = 38, TextAlign = ContentAlignment.MiddleLeft,
        FlatStyle = FlatStyle.Flat, Margin = new Padding(6, 2, 4, 2), Font = Theme.Body,
    }.Also(b =>
    {
        b.FlatAppearance.BorderSize = 0;
        b.Click += (_, _) => ShowPage(name);
    });

    /// <summary>How many pixels of the current page are below the visible area (0 if it fits).</summary>
    internal int PageOverflow()
        => _content.Controls.Count > 0 && _content.Controls[0] is ScrollableControl page
            ? Math.Max(0, page.DisplayRectangle.Height - page.ClientSize.Height)
            : 0;

    /// <summary>Scale factor from 96-DPI design pixels to this monitor.</summary>
    private float S => DeviceDpi / 96f;
    private int Px(int value) => (int)Math.Round(value * S);
    private Size Px(Size size) => new(Px(size.Width), Px(size.Height));
    private Padding Px(Padding p) => new(Px(p.Left), Px(p.Top), Px(p.Right), Px(p.Bottom));

    public void ShowPage(string page)
    {
        _page = page;
        _building = true;
        try
        {
            _content.SuspendLayout();
            foreach (Control old in _content.Controls.Cast<Control>().ToList())
                old.Dispose();
            _statusLine = _statusDetail = null;
            _alertList = null;
            var control = _pages[page]();
            control.Scale(new SizeF(S, S));
            control.Dock = DockStyle.Fill;
            _content.Controls.Add(control);
            Theme.Apply(_content);
            foreach (Button b in _nav.Controls)
            {
                var active = b.Name == page;
                b.BackColor = active ? Theme.Panel : Theme.Back;
                b.ForeColor = active ? Theme.Gold : Theme.Text;
            }
            _content.ResumeLayout();
            RefreshStatus();
        }
        finally
        {
            _building = false;
        }
    }

    // ---- page building blocks ----

    private static FlowLayoutPanel Page() => new()
    {
        FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, Padding = new Padding(0)
    };

    private static Label H(string text) => Theme.Label(text, Theme.Heading, Theme.Gold).Also(l => l.Margin = new Padding(0, 4, 0, 6));

    private static Label P(string text, int width = 560) => new Label
    {
        Text = text, AutoSize = true, MaximumSize = new Size(width, 0), ForeColor = Theme.Dim, Font = Theme.Body, Margin = new Padding(0, 0, 0, 10)
    };

    private CheckBox Toggle(string text, bool value, Action<bool> set, string? hint = null)
    {
        var box = new CheckBox { Text = text, Checked = value, AutoSize = true, Margin = new Padding(0, 4, 0, hint is null ? 4 : 0), Cursor = Cursors.Hand };
        box.CheckedChanged += (_, _) => { if (!_building) set(box.Checked); };
        return box;
    }

    /// <summary>Save a slider after it settles (mouse, keyboard or wheel).</summary>
    private void Debounced(TrackBar bar, Action save)
    {
        var timer = new System.Windows.Forms.Timer { Interval = 350 };
        timer.Tick += (_, _) => { timer.Stop(); save(); };
        bar.ValueChanged += (_, _) => { if (_building) return; timer.Stop(); timer.Start(); };
        bar.Disposed += (_, _) => { if (timer.Enabled) { timer.Stop(); save(); } timer.Dispose(); };
    }

    private static Button Action(string text, Func<Task> onClick, int width = 0)
        => Action(text, () => { _ = onClick(); }, width);

    private static Button Action(string text, Action onClick, int width = 0)
    {
        var b = new Button { Text = text, AutoSize = false, Width = Math.Max(width, Theme.TextWidth(text, Theme.Body) + 28), Height = 32, Margin = new Padding(0, 4, 8, 4) };
        b.Click += (_, _) => onClick();
        return b;
    }

    private static FlowLayoutPanel Row(params Control[] controls)
    {
        var row = new FlowLayoutPanel { FlowDirection = FlowDirection.LeftToRight, AutoSize = true, WrapContents = false, Margin = new Padding(0, 2, 0, 2) };
        row.Controls.AddRange(controls);
        return row;
    }

    private static Label Field(string text) => Theme.Label(text).Also(l => { l.Margin = new Padding(0, 9, 8, 0); l.Width = 150; l.AutoSize = false; });

    // ---- pages ----

    private Control StatusPage()
    {
        var page = Page();
        _statusLine = Theme.Label("", Theme.Heading, Theme.Text).Also(l => l.Margin = new Padding(0, 0, 0, 2));
        _statusDetail = P("");
        page.Controls.Add(_statusLine);
        page.Controls.Add(_statusDetail);
        // Phase E: how the calls have fared, and proposals waiting for the pilot (details on the phone's Trust page)
        if (_computer.Feature<TrustFeature>() is { } trust)
            page.Controls.Add(P(trust.SummaryLine()));
        page.Controls.Add(Row(
            Action("Test voice", PreviewSpeech).Also(b => b.Enabled = _computer.Config.Voice),
            Action(_computer.Config.Voice ? "Mute" : "Unmute", () => { Set(c => c.Voice = !c.Voice); ShowPage("Status"); }),
            Action("Open alert log", () => Open(_computer.AlertLogPath))));
        page.Controls.Add(H("Recent alerts"));
        _alertList = new ListView
        {
            View = View.Details, FullRowSelect = true, HeaderStyle = ColumnHeaderStyle.Nonclickable, Width = 560, Height = 250,
            Font = Theme.Small, Margin = new Padding(0, 0, 0, 0)
        };
        _alertList.Columns.Add("Time", Px(60));
        _alertList.Columns.Add("Type", Px(80));
        _alertList.Columns.Add("Alert", Px(400));
        _alertList.DoubleClick += (_, _) =>
        {
            if (_alertList.SelectedItems.Count > 0 && _alertList.SelectedItems[0].Tag is string url) Open(url);
        };
        page.Controls.Add(_alertList);
        page.Controls.Add(P("Double-click a kill to open it on zKillboard.", 560).Also(l => l.Margin = new Padding(0, 6, 0, 0)));
        return page;
    }

    private void RefreshStatus()
    {
        if (_statusLine is null || _statusDetail is null || _alertList is null) return;
        var s = _computer.Summary;
        var c = _computer.Config;
        (string text, Color color) line = s.Setup is not null ? (s.Setup, Theme.Warn)
            : !s.Active ? ("Standing by — another instance is active", Theme.Dim)
            : s.Character is null ? ("Online — log in a character to start", Theme.Warn)
            : s.Online ? ($"Active · {s.Character} · {s.System ?? "in space"}", Theme.Good)
            : ($"Active · {s.Character} is offline", Theme.Dim);
        _statusLine.Text = line.text;
        _statusLine.ForeColor = line.color;
        var features = new List<string>();
        if (c.Killfeed) features.Add($"kills within {c.Radius} jumps");
        if (c.ChatIntel) features.Add($"intel channels ({string.Join(", ", c.IntelChannels)})");
        if (c.CombatAlerts) features.Add("tackle warnings");
        if (c.SystemReports) features.Add("jump reports");
        if (c.Watchers) features.Add("watchers");
        _statusDetail.Text = (c.Voice ? "Voice on. " : "Voice muted. ") + "Watching: " + (features.Count > 0 ? string.Join(", ", features) : "nothing") +
                             (s.Active ? $". {s.KillsSeen:N0} kills checked since start." : ".");

        var alerts = _computer.Recent(60);
        if (alerts.Count == 0 && _alertList.Items.Count == 1 && _alertList.Items[0].Tag2() is null) return;
        if (_alertList.Items.Count == alerts.Count && _alertList.Items.Count > 0 &&
            (DateTime?)_alertList.Items[0].Tag2() == alerts[^1].Time) return;
        _alertList.BeginUpdate();
        _alertList.Items.Clear();
        foreach (var a in Enumerable.Reverse(alerts))
        {
            var item = new ListViewItem([a.Time.ToLocalTime().ToString("HH:mm"), a.Kind, a.Text])
            {
                Tag = a.Url,
                ForeColor = a.Priority >= 2 ? Theme.Bad : a.Priority == 1 ? Theme.Warn : Theme.Dim,
                ToolTipText = a.Text
            };
            item.SubItems[0].Tag = a.Time;
            _alertList.Items.Add(item);
        }
        if (alerts.Count == 0)
            _alertList.Items.Add(new ListViewItem(["", "", s.Active ? "No alerts yet. They appear here as they happen." : "Alerts appear in the active instance."]) { ForeColor = Theme.Dim });
        // Last column fills the rest, so no unpainted header strip remains
        _alertList.Columns[2].Width = Math.Max(Px(200), _alertList.ClientSize.Width - _alertList.Columns[0].Width - _alertList.Columns[1].Width);
        _alertList.EndUpdate();
    }

    private Control AlertsPage()
    {
        var c = _computer.Config;
        var page = Page();
        page.Controls.Add(H("What to watch"));
        page.Controls.Add(Toggle("Kills near me (live killfeed from zKillboard)", c.Killfeed, v => Set(x => x.Killfeed = v)));
        page.Controls.Add(Toggle("Intel channels (system names in chat)", c.ChatIntel, v => Set(x => x.ChatIntel = v)));
        var channels = new TextBox { Text = string.Join(", ", c.IntelChannels), Width = 300, Margin = new Padding(24, 0, 8, 4) };
        page.Controls.Add(Row(channels, Action("Save channels", () =>
            { Set(x => x.IntelChannels = channels.Text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList()); Toast("Saved."); })));
        page.Controls.Add(P("A chat channel is watched when its name contains any of these words (e.g. \"intel\" matches \"Delve.Intel\").").Also(l => l.Margin = new Padding(24, 0, 0, 8)));
        page.Controls.Add(Toggle("Tackle warnings (warp scramble, disruption, web, neut on you)", c.CombatAlerts, v => Set(x => x.CombatAlerts = v)));
        page.Controls.Add(Toggle("Jump reports (security and recent player kills of each new system)", c.SystemReports, v => Set(x => x.SystemReports = v)));
        page.Controls.Add(Toggle("Watchers: skill queue, industry, wars and attacks, undercut orders, PI", c.Watchers, v => Set(x => x.Watchers = v)));
        page.Controls.Add(Toggle("Windows notifications for urgent alerts", c.Notifications, v => Set(x => x.Notifications = v)));
        page.Controls.Add(Toggle("Auto-analyze EVE copies", c.ClipboardIntel, v => Set(x => x.ClipboardIntel = v)));
        page.Controls.Add(Row(Action("Analyze clipboard", async () =>
        {
            if (_clipboard is null) return;
            var message = await _clipboard.AnalyzeClipboardAsync();
            if (!IsDisposed) Toast(message);
        }).Also(b => b.Enabled = _clipboard is not null)));

        page.Controls.Add(H("Range"));
        var radius = new NumericUpDown { Minimum = 0, Maximum = 30, Value = c.Radius, Width = 70 };
        radius.ValueChanged += (_, _) => { if (!_building) Set(x => x.Radius = (int)radius.Value); };
        page.Controls.Add(Row(Field("Jumps around me"), radius));
        page.Controls.Add(P("Kills and intel within this many jumps are reported. Kills within 2 jumps (or in your system) are spoken; farther ones are only logged."));

        page.Controls.Add(H("Your red list"));
        var red = new TextBox { Text = string.Join(", ", c.RedList), Width = 420, Margin = new Padding(0, 0, 8, 4) };
        page.Controls.Add(Row(red, Action("Save", () =>
            { Set(x => x.RedList = red.Text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList()); Toast("Saved."); })));
        page.Controls.Add(P("Pilots, corporations or alliances you consider hostile. Pilot checks flag them as RED LIST."));

        return page;
    }

    private Control DeliveryPage()
    {
        var c = _computer.Config;
        var page = Page();
        page.Controls.Add(H("Each alert type"));
        string[] labels = ["Default", "Urgent", "Notable", "Off"];
        foreach (var (kind, label) in EventRule.Kinds)
        {
            var mode = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 190 };
            mode.Items.AddRange(labels);
            mode.SelectedIndex = Array.IndexOf(EventRule.Modes, EventRule.ModeOf(c.Events.GetValueOrDefault(kind)));
            var k = kind;
            mode.SelectedIndexChanged += (_, _) =>
            {
                if (_building || mode.SelectedIndex < 0) return;
                Set(x =>
                {
                    var speak = x.Events.GetValueOrDefault(k)?.Speak ?? true;
                    var rule = EventRule.FromMode(EventRule.Modes[mode.SelectedIndex], speak);
                    if (rule is null) x.Events.Remove(k);
                    else x.Events[k] = rule;
                });
            };
            page.Controls.Add(Row(Theme.Label(label).Also(l => { l.AutoSize = false; l.Width = 330; l.Margin = new Padding(0, 9, 8, 0); }), mode));
        }

        page.Controls.Add(H("Beyond the speakers"));
        page.Controls.Add(Toggle("Turn EVE's own sound down while the computer speaks", c.DuckEve, v => Set(x => x.DuckEve = v)));

        page.Controls.Add(Theme.Label("Urgent alerts to my phone (ntfy topic or Discord webhook URL)").Also(l => l.Margin = new Padding(0, 10, 0, 2)));
        var push = new TextBox { Text = c.PushUrl ?? "", Width = 380, Margin = new Padding(0, 0, 8, 4) };
        page.Controls.Add(Row(push,
            Action("Save", () => { Set(x => x.PushUrl = string.IsNullOrWhiteSpace(push.Text) ? null : push.Text.Trim()); Toast("Saved."); }),
            Action("Test", () => { if (!string.IsNullOrWhiteSpace(push.Text)) _ = _computer.Ambient.PushAsync(push.Text.Trim(), "EVE Board Computer", "Test: urgent alerts will arrive here.", false, CancellationToken.None); Toast("Sent."); })));
        var idle = new NumericUpDown { Minimum = 0, Maximum = 120, Value = Math.Clamp(c.PushIdleMinutes, 0, 120), Width = 70 };
        idle.ValueChanged += (_, _) => { if (!_building) Set(x => x.PushIdleMinutes = (int)idle.Value); };
        page.Controls.Add(Row(Field("Only after idle (min)"), idle));
        page.Controls.Add(P("ntfy: install the ntfy app, subscribe to a hard-to-guess topic, paste https://ntfy.sh/<topic>. Anyone who knows the topic can read it, so make it long. 0 minutes = always push."));

        page.Controls.Add(H("Contract watch"));
        page.Controls.Add(Theme.Label("Ships and items to watch public contracts for (comma-separated)").Also(l => l.Margin = new Padding(0, 6, 0, 2)));
        var watch = new TextBox { Text = c.ContractWatch ?? "", Width = 380, Margin = new Padding(0, 0, 8, 4), PlaceholderText = "Confessor, Imperial Navy Heat Sink" };
        page.Controls.Add(Row(watch, Action("Save", () => { Set(x => x.ContractWatch = string.IsNullOrWhiteSpace(watch.Text) ? null : watch.Text.Trim()); Toast("Saved."); })));
        var disc = new NumericUpDown { Minimum = 0, Maximum = 90, Value = (decimal)Math.Clamp(c.ContractMinDiscount, 0, 90), Width = 70 };
        disc.ValueChanged += (_, _) => { if (!_building) Set(x => x.ContractMinDiscount = (double)disc.Value); };
        page.Controls.Add(Row(Field("Announce at % under parts"), disc));
        page.Controls.Add(P($"Checked every 30 minutes within {c.ContractJumps} jumps and at Jita and Amarr. Contracts asking for items back or whose title names something not inside are never announced."));

        page.Controls.Add(Theme.Label("Philips Hue: flash the lights on urgent alerts").Also(l => l.Margin = new Padding(0, 6, 0, 2)));
        var bridge = new TextBox { Text = c.HueBridge ?? "", Width = 160, Margin = new Padding(0, 0, 8, 4) };
        var hueState = Theme.Label(string.IsNullOrEmpty(c.HueKey) ? "not paired" : "paired", Theme.Small, string.IsNullOrEmpty(c.HueKey) ? Theme.Dim : Theme.Good).Also(l => l.Margin = new Padding(0, 10, 0, 0));
        page.Controls.Add(Row(bridge,
            Action("Find", async () =>
            {
                try { var found = await _computer.Ambient.HueDiscoverAsync(CancellationToken.None); if (found.Count > 0) bridge.Text = found[0]; Toast(found.Count > 0 ? $"Found {found[0]}." : "No bridge found."); }
                catch (HttpRequestException) { Toast("Discovery failed: type the bridge's IP address."); }
            }),
            Action("Pair", async () =>
            {
                try
                {
                    var key = await _computer.Ambient.HuePairAsync(bridge.Text.Trim(), CancellationToken.None);
                    Set(x => { x.HueBridge = bridge.Text.Trim(); x.HueKey = key; });
                    hueState.Text = "paired";
                    hueState.ForeColor = Theme.Good;
                }
                catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or System.Text.Json.JsonException)
                {
                    MessageBox.Show(this, ex.Message, "Philips Hue");
                }
            }),
            Action("Test", () => { if (c.HueBridge is { } hb && c.HueKey is { } hk) _ = _computer.Ambient.HueFlashAsync(hb, hk, c.HueGroup, CancellationToken.None); }),
            Action("Unpair", () => { Set(x => { x.HueBridge = null; x.HueKey = null; }); hueState.Text = "not paired"; hueState.ForeColor = Theme.Dim; }),
            hueState));
        page.Controls.Add(P("Press the round link button on the bridge, then Pair within 30 seconds. The lights only flash for urgent alerts."));
        return page;
    }

    private Control VoicePage()
    {
        var c = _computer.Config;
        var page = Page();
        page.Controls.Add(H("Voice"));
        page.Controls.Add(Toggle("Speak alerts", c.Voice, v => { Set(x => x.Voice = v); ShowPage(_page); }));
        page.Controls.Add(Toggle("Soft chime before each alert (two notes = notable, three = urgent)", c.Chimes, v => Set(x => x.Chimes = v)));

        var speak = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 220 };
        speak.Items.AddRange(["Urgent only", "Notable and urgent", "Everything"]);
        speak.SelectedIndex = Math.Clamp(2 - c.SpeakPriority, 0, 2);
        speak.SelectedIndexChanged += (_, _) => { if (!_building) Set(x => x.SpeakPriority = 2 - speak.SelectedIndex); };
        page.Controls.Add(Row(Field("Speak"), speak));

        var volume = new TrackBar { Minimum = 5, Maximum = 100, TickFrequency = 10, Value = (int)Math.Round(c.Volume * 100), Width = 240, AutoSize = false, Height = 30 };
        Debounced(volume, () => Set(x => x.Volume = volume.Value / 100.0));
        page.Controls.Add(Row(Field("Volume"), volume));

        var rate = new TrackBar { Minimum = -5, Maximum = 5, TickFrequency = 1, Value = Math.Clamp(c.VoiceRate, -5, 5), Width = 240, AutoSize = false, Height = 30 };
        Debounced(rate, () => Set(x => x.VoiceRate = rate.Value));
        page.Controls.Add(Row(Field("Speed"), rate));
        page.Controls.Add(Row(Action("Test voice", PreviewSpeech).Also(b => b.Enabled = c.Voice)));

        page.Controls.Add(H("Voice commands"));
        page.Controls.Add(Toggle("Listen for a command when I press the hotkey", c.VoiceCommands, v => Set(x => x.VoiceCommands = v)));
        var hotkey = new TextBox { Text = c.VoiceCommandHotkey, Width = 180, Margin = new Padding(0, 0, 8, 4) };
        page.Controls.Add(Row(Field("Hotkey"), hotkey, Action("Save", () => { Set(x => x.VoiceCommandHotkey = hotkey.Text.Trim()); Toast("Saved."); })));
        page.Controls.Add(P("Say: \"status\", \"repeat\", \"mute\" (ten minutes), \"unmute\", \"session\", \"briefing\", \"danger\", \"what should I do\" or \"time\" — optionally after \"computer\". Recognition is offline (Windows); the hotkey goes to this app, never to EVE."));

        page.Controls.Add(H("Which voice"));
        var engines = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 320 };
        var options = new List<(string Label, Action Select)>();
        foreach (var w in _computer.WindowsVoiceNames())
            options.Add(($"Windows: {w}", () => Set(x => { x.VoiceEngine = "windows"; x.VoiceName = w; })));
        var installed = _setup.InstalledVoices.ToHashSet();
        foreach (var v in DataSetup.Voices.Keys)
        {
            var name = v;
            options.Add(($"Natural: {Pretty(v)}{(installed.Contains(v) && _setup.PiperInstalled ? "" : "  (download ~63 MB)")}", () =>
            {
                if (installed.Contains(name) && _setup.PiperInstalled)
                    Set(x => { x.VoiceEngine = "piper"; x.PiperVoice = name; });
                else
                    Download($"Natural voice {Pretty(name)}", async ct =>
                    {
                        await _setup.InstallPiperAsync(name, ct);
                        Set(x => { x.VoiceEngine = "piper"; x.PiperVoice = name; });
                    });
            }));
        }
        foreach (var o in options) engines.Items.Add(o.Label);
        var current = c.VoiceEngine == "piper"
            ? options.FindIndex(o => o.Label.StartsWith($"Natural: {Pretty(c.PiperVoice)}"))
            : options.FindIndex(o => o.Label == $"Windows: {c.VoiceName}");
        engines.SelectedIndex = current >= 0 ? current : 0;
        engines.SelectedIndexChanged += (_, _) => { if (!_building && engines.SelectedIndex >= 0) options[engines.SelectedIndex].Select(); };
        page.Controls.Add(engines);
        page.Controls.Add(P("Natural voices run fully offline (Piper, MIT license) and sound much less robotic. Downloads are verified before use.").Also(l => l.Margin = new Padding(0, 6, 0, 0)));

        page.Controls.Add(H("No speech"));
        foreach (var (kind, label) in EventRule.Kinds)
            page.Controls.Add(Toggle(label, c.Events.GetValueOrDefault(kind)?.Speak == false, mute => Set(x =>
            {
                var mode = EventRule.ModeOf(x.Events.GetValueOrDefault(kind));
                var rule = EventRule.FromMode(mode, speak: !mute);
                if (rule is null) x.Events.Remove(kind);
                else x.Events[kind] = rule;
            })));
        return page;
    }

    private Control CharactersPage()
    {
        var page = Page();
        page.Controls.Add(H("Characters"));
        var chars = Characters();
        if (chars.Count == 0)
            page.Controls.Add(P("No character yet. Log in with your EVE account: your browser opens CCP's login page, you pick a character and approve. " +
                                "Your login stays on this PC, encrypted for your Windows account."));
        foreach (var ch in chars)
        {
            var follow = _computer.Config.Character is null && chars.Count == 1 || string.Equals(_computer.Config.Character, ch.Name, StringComparison.OrdinalIgnoreCase);
            page.Controls.Add(Row(
                Theme.Label($"{ch.Name}{(follow ? "  · followed" : "")}", Theme.Body, follow ? Theme.Gold : Theme.Text).Also(l => { l.AutoSize = false; l.Width = 260; l.Margin = new Padding(0, 9, 8, 0); }),
                Theme.Label($"{ch.Scopes.Count} permissions", Theme.Small, Theme.Dim).Also(l => { l.AutoSize = false; l.Width = 110; l.Margin = new Padding(0, 10, 8, 0); }),
                Action("Follow", () => { Set(x => x.Character = ch.Name); ShowPage("Characters"); }).Also(b => b.Visible = !follow),
                Action("Log out", () =>
                {
                    if (MessageBox.Show(this, $"Forget {ch.Name}'s login on this PC?", "Log out", MessageBoxButtons.YesNo) == DialogResult.Yes)
                    {
                        _sso.Logout(ch.CharacterId);
                        ShowPage("Characters");
                    }
                })));
        }
        page.Controls.Add(Row(Action("Log in a character…", Login, 200)));
        page.Controls.Add(P("To revoke access completely, also remove the app on CCP's third-party applications page.").Also(l => l.Margin = new Padding(0, 14, 0, 0)));
        return page;
    }

    private Control ClaudePage()
    {
        var page = Page();
        page.Controls.Add(H("Use EVE Board Computer with Claude"));
        page.Controls.Add(P("Claude can read your character, simulate fits, plan skills, check prices and routes, and act in game (set destination, save fits) — over a hundred tools. " +
                            "Claude talks to this app's board computer (a private local channel); without the app running, Claude starts it in the background."));
        var cli = $"claude mcp add eve-board-computer -s user -- \"{ExePath}\"";
        page.Controls.Add(Theme.Label("Claude Code", Theme.Body, Theme.Text));
        page.Controls.Add(new TextBox { Text = cli, ReadOnly = true, Width = 570, Margin = new Padding(0, 4, 0, 4) });
        page.Controls.Add(Row(Action("Copy command", () => { Clipboard.SetText(cli); Toast("Copied. Paste it into a terminal."); })));
        var json = "{\n  \"mcpServers\": {\n    \"eve-board-computer\": { \"command\": \"" + ExePath.Replace("\\", "\\\\") + "\" }\n  }\n}";
        page.Controls.Add(Theme.Label("Claude Desktop (claude_desktop_config.json)", Theme.Body, Theme.Text).Also(l => l.Margin = new Padding(0, 12, 0, 0)));
        page.Controls.Add(new TextBox { Text = json.Replace("\n", Environment.NewLine), ReadOnly = true, Multiline = true, Width = 570, Height = 96, Margin = new Padding(0, 4, 0, 4), Font = new Font("Consolas", 9f) });
        page.Controls.Add(Row(Action("Copy config", () => { Clipboard.SetText(json); Toast("Copied."); }),
            Action("Strategist prompt", () => Open(TrayApp.RepoUrl + "/blob/main/docs/strategist-prompt.md"))));
        page.Controls.Add(P("Try: \"give me a sitrep\", \"is this fit good for Abyssal T2?\", \"plan my skills for a Paladin\", or paste your Local list and ask who is dangerous.").Also(l => l.Margin = new Padding(0, 10, 0, 0)));
        return page;
    }

    private Control PhonePage()
    {
        var page = Page();
        var c = _computer.Config;
        page.Controls.Add(H("Web control center"));
        page.Controls.Add(P("A dashboard for your phone or any screen at home: live alerts, briefing, intel, contracts, your character and every setting. " +
                            "Only devices you pair can use it; nothing is reachable from the internet."));
        page.Controls.Add(Toggle("Web control center on", c.WebUi, v => { Set(x => x.WebUi = v); ShowPage("Phone"); }));
        var port = new NumericUpDown { Minimum = 1024, Maximum = 65535, Value = Math.Clamp(c.WebUiPort, 1024, 65535), Width = 90 };
        port.ValueChanged += (_, _) => { if (!_building) Set(x => x.WebUiPort = (int)port.Value); };
        page.Controls.Add(Row(Field("Port"), port));
        if (!c.WebUi)
        {
            page.Controls.Add(P("When you switch it on, Windows may ask whether to allow the app on your networks: allow Private networks only. It listens only on this PC, your home-network address and Tailscale."));
            return page;
        }

        var addresses = EveBoardComputer.WebUi.WebUiServer.Addresses(c.WebUiPort);
        // Each visit to this page shows a fresh code, valid for 15 minutes and for one device
        var token = EveBoardComputer.WebUi.WebUiAccess.NewCode();
        var (here, phone) = PairingLinks(c.WebUiPort, token, addresses);
        if (phone is not null)
        {
            try
            {
                using var qr = new QRCoder.QRCodeGenerator();
                var png = new QRCoder.PngByteQRCode(qr.CreateQrCode(phone, QRCoder.QRCodeGenerator.ECCLevel.M)).GetGraphic(6, [7, 9, 13], [217, 226, 236]);
                using var stream = new MemoryStream(png);
                using var image = Image.FromStream(stream);
                var preview = new Bitmap(image);
                var picture = new PictureBox { Image = preview, SizeMode = PictureBoxSizeMode.Zoom, Size = new Size(190, 190), Margin = new Padding(0, 8, 0, 4) };
                picture.Disposed += (_, _) => preview.Dispose();
                page.Controls.Add(picture);
                page.Controls.Add(P("Scan to pair your phone."));
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                page.Controls.Add(P("Open the address and enter the pairing code."));
            }
        }
        else page.Controls.Add(P("No LAN address. Pair on this PC."));
        foreach (var (url, kind) in addresses)
            page.Controls.Add(Row(Theme.Label($"{url}   ({kind})", Theme.Body, Theme.Text).Also(l => l.Margin = new Padding(0, 6, 8, 0)),
                Action("Copy", () => { Clipboard.SetText(url); Toast("Copied."); })));
        page.Controls.Add(Row(Theme.Label($"Pairing code: {token}  (15 minutes, one device)", Theme.Body, Theme.Text).Also(l => l.Margin = new Padding(0, 6, 8, 0)),
            Action("New code", () => ShowPage("Phone")),
            Action("Open here", () => LaunchDashboard(here))));
        page.Controls.Add(P("Away from home: with Tailscale on the phone, the Tailscale address works anywhere."));

        // Paired devices, each signed out on its own
        var sessions = EveBoardComputer.WebUi.WebUiAccess.Sessions();
        page.Controls.Add(H("Paired devices"));
        if (sessions.Count == 0)
            page.Controls.Add(P("None yet."));
        foreach (var sdev in sessions.OrderByDescending(x => x.LastSeen))
        {
            var hash = sdev.Hash;
            page.Controls.Add(Row(Theme.Label($"{sdev.Device} · paired {sdev.Created.ToLocalTime():yyyy-MM-dd} · last seen {sdev.LastSeen.ToLocalTime():yyyy-MM-dd HH:mm}", Theme.Body, Theme.Text).Also(l => l.Margin = new Padding(0, 6, 8, 0)),
                Action("Sign out", () => { EveBoardComputer.WebUi.WebUiAccess.SignOut(hash); ShowPage("Phone"); })));
        }
        if (sessions.Count > 1)
            page.Controls.Add(Row(Action("Sign out all devices", () => { EveBoardComputer.WebUi.WebUiAccess.SignOutAll(); Toast("All devices signed out."); ShowPage("Phone"); })));
        return page;
    }

    private Control DataPage()
    {
        var page = Page();
        page.Controls.Add(H("Data"));
        page.Controls.Add(P($"EVE static data: {(_setup.SdeInstalled ? "installed" : "missing — downloads automatically")}. " +
                            $"Wormhole statics: {(_setup.StaticsInstalled ? "installed" : "missing")}."));
        page.Controls.Add(Row(Action("Update static data", () => Download("EVE static data", ct => _setup.UpdateAllAsync(ct))),
            Action("Open data folder", () => Open(DataPaths.Root))));
        page.Controls.Add(P("After a big EVE patch, update the static data so new ships and changed modules are known.").Also(l => l.Margin = new Padding(0, 6, 0, 10)));

        var baseline = DangerBaseline.Load();
        page.Controls.Add(Toggle("Load optional modules from the data folder (not part of releases; restart to apply)", _computer.Config.OptionalModules, v => Set(x => x.OptionalModules = v)));
        // Each module file must be approved by its hash; a changed file needs approving again
        foreach (var f in EveBoardComputer.Modules.ModuleLoader.Scan())
        {
            var approved = _computer.Config.ApprovedModules.TryGetValue(f.Name, out var h) && h.Equals(f.Sha256, StringComparison.OrdinalIgnoreCase);
            var running = _computer.Modules.Any(m => m.Path == f.Path);
            page.Controls.Add(Row(Theme.Label($"{f.Name}: {(running ? "running" : approved ? "approved (restart to load)" : "not approved")} · SHA-256 {f.Sha256[..12]}…", Theme.Body, Theme.Text).Also(l => l.Margin = new Padding(0, 6, 8, 0)),
                approved
                    ? Action("Revoke", () => { Set(x => x.ApprovedModules.Remove(f.Name)); ShowPage("Data"); })
                    : Action("Approve", () => { Set(x => x.ApprovedModules[f.Name] = f.Sha256); Toast("Approved. Restart the app to load it."); ShowPage("Data"); })));
        }
        page.Controls.Add(P("Optional modules are not part of releases: built from source and copied to modules\\<Name>\\ in the data folder, then approved here. They run with your rights; grey-area modules are your own risk under CCP's rules.").Also(l => l.Margin = new Padding(0, 0, 0, 10)));
        page.Controls.Add(Toggle("Danger baseline from CCP's monthly economic report (about 70 MB once a month, about 2 MB kept)", _computer.Config.DangerBaseline, v => Set(x => x.DangerBaseline = v)));
        page.Controls.Add(P(baseline is null ? "Not downloaded yet." : $"Using {baseline.Month[..4]}-{baseline.Month[4..]}: jump reports say when a system is busier than usual for the hour.").Also(l => l.Margin = new Padding(24, 0, 0, 10)));

        page.Controls.Add(H("Windows"));
        page.Controls.Add(Toggle("Start with Windows", Autostart.Enabled, v => Autostart.Enabled = v));

        page.Controls.Add(H("About"));
        var version = typeof(MainWindow).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";
        page.Controls.Add(P($"EVE Board Computer {version} · MIT license · fan-made, not affiliated with CCP Games."));
        page.Controls.Add(Row(Action("Project page", () => Open(TrayApp.RepoUrl)), Action("Report a problem", () => Open(TrayApp.RepoUrl + "/issues"))));
        return page;
    }

    // ---- actions ----

    private void PreviewSpeech()
    {
        try { _computer.Say("Intel. Tama, two jumps out.", 2); }
        catch (ToolUserException ex) { Toast(ex.Message); }
    }

    /// <summary>Login result when this window is already gone.</summary>
    public event Action<string>? LoginFinished;

    private void Login()
    {
        if (!_sso.Configured)
        {
            MessageBox.Show(this, "No EVE application Client ID is configured (EveSso:ClientId in appsettings.json).", "EVE Board Computer");
            return;
        }
        try
        {
            var (_, completion, _) = _sso.BeginLogin();
            Toast("Finish the login in your browser.");
            completion.ContinueWith(t =>
            {
                var message = (t.IsCompletedSuccessfully ? t.Result?.Message : null) ?? "Login failed.";
                if (IsDisposed || !IsHandleCreated)
                {
                    LoginFinished?.Invoke(message); // the window was closed: the tray tells the user
                    return;
                }
                try
                {
                    BeginInvoke(() =>
                    {
                        Toast(message);
                        ShowPage("Characters");
                    });
                }
                catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
                {
                    LoginFinished?.Invoke(message);
                }
            }, TaskScheduler.Default);
        }
        catch (InvalidOperationException ex)
        {
            MessageBox.Show(this, ex.Message, "EVE Board Computer");
        }
    }

    private void Download(string label, Func<CancellationToken, Task> work)
    {
        using var dialog = new ProgressDialog(label, work, () => _setup.Progress);
        dialog.ShowDialog(this);
        ShowPage(_page);
    }

    private void Toast(string text)
    {
        var tip = new ToolTip { IsBalloon = false, BackColor = Theme.Panel, ForeColor = Theme.Text };
        tip.Show(text, this, ClientSize.Width / 2 - 120, ClientSize.Height - 60, 2500);
    }

    private static string Pretty(string voice) => voice switch
    {
        "en_GB-jenny_dioco-medium" => "Jenny (British)",
        "en_GB-alan-medium" => "Alan (British)",
        "en_US-amy-medium" => "Amy (American)",
        "en_US-lessac-medium" => "Lessac (American)",
        _ => voice
    };

    internal static (Uri Here, string? Phone) PairingLinks(int port, string token, IReadOnlyList<(string Url, string Kind)> addresses)
    {
        var fragment = $"pair={Uri.EscapeDataString(token)}";
        return (DashboardAddress(port, fragment), addresses.Count == 0 ? null : $"{addresses[0].Url}/#{fragment}");
    }

    private static Uri DashboardAddress(int port, string fragment)
        => new UriBuilder(Uri.UriSchemeHttp, "localhost", port) { Fragment = fragment }.Uri;

    private void LaunchDashboard(Uri address)
    {
        if (!Launch(address.AbsoluteUri)) Toast("Could not open the dashboard.");
    }

    internal static void Open(string target)
    {
        if (CanOpen(target)) Launch(target);
    }

    internal static bool CanOpen(string target)
        => target.StartsWith("https://", StringComparison.Ordinal) || Path.IsPathRooted(target);

    private static bool Launch(string target)
    {
        try
        {
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
            return true;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _refresh.Dispose();
            _computer.ConfigChanged -= OnConfigChanged;
        }
        base.Dispose(disposing);
    }
}

/// <summary>Modal download progress with cancel.</summary>
internal sealed class ProgressDialog : Form
{
    public ProgressDialog(string label, Func<CancellationToken, Task> work, Func<string?> progress)
    {
        Text = label;
        AutoScaleDimensions = new SizeF(96f, 96f); // sizes below are 96-DPI pixels
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(440, 130);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = MaximizeBox = false;
        var status = new Label { Text = "Starting…", Location = new Point(16, 16), Size = new Size(408, 40) };
        var bar = new ProgressBar { Style = ProgressBarStyle.Marquee, Location = new Point(16, 58), Size = new Size(408, 14) };
        var cancel = new Button { Text = "Cancel", Location = new Point(344, 86), Size = new Size(80, 30) };
        Controls.AddRange([status, bar, cancel]);
        Theme.Apply(this);
        Shown += async (_, _) =>
        {
            using var cts = new CancellationTokenSource();
            using var timer = new System.Windows.Forms.Timer { Interval = 300 };
            timer.Tick += (_, _) => status.Text = progress() ?? status.Text;
            var running = Task.Run(() => work(cts.Token));
            cancel.Click += CancelClicked;
            FormClosing += ClosingDuringDownload;
            timer.Start();
            try
            {
                await running;
                timer.Stop();
                if (!IsDisposed && Visible)
                {
                    cancel.Enabled = false;
                    status.Text = "Done.";
                    await Task.Delay(600);
                }
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
            catch (Exception ex)
            {
                timer.Stop();
                if (!IsDisposed && Visible)
                    MessageBox.Show(this, $"{label} failed: {ex.Message}", "EVE Board Computer", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            finally
            {
                timer.Stop();
                try
                {
                    if (!IsDisposed && Visible) Close();
                }
                finally
                {
                    FormClosing -= ClosingDuringDownload;
                    cancel.Click -= CancelClicked;
                }
            }

            void CancelClicked(object? sender, EventArgs e) => CancelDownload();

            void ClosingDuringDownload(object? sender, FormClosingEventArgs e)
            {
                if (running.IsCompleted) return;
                e.Cancel = true;
                CancelDownload();
            }

            void CancelDownload()
            {
                if (running.IsCompleted || cts.IsCancellationRequested) return;
                timer.Stop();
                cancel.Enabled = false;
                status.Text = "Cancelling…";
                cts.Cancel();
            }
        };
    }
}

internal static class ControlExtensions
{
    /// <summary>Configure inline: new Label().Also(l => …).</summary>
    public static T Also<T>(this T value, Action<T> configure)
    {
        configure(value);
        return value;
    }

    public static DateTime? Tag2(this ListViewItem item) => item.SubItems[0].Tag as DateTime?;
}
