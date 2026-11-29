using System.Diagnostics;
using System.Drawing;
using System.Text.Json;
using System.Windows.Forms;
using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.Sde;
using EveBoardComputer.Setup;
using EveBoardComputer.WebUi;

namespace EveBoardComputer.Tray;

/// <summary>
/// Live status, recent alerts, characters and settings.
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
    private readonly ToolTip _toast = new() { BackColor = Theme.Panel, ForeColor = Theme.Text };
    private readonly Dictionary<string, Func<Control>> _pages = new();
    private string _page = "Status";
    private string _setting = "Phone";
    private bool _phoneAdvanced;
    private readonly string? _startPage;
    private bool _building;
    // Set while this window changes settings, so its own change doesn't rebuild the page under the user
    private bool _selfChange;
    private Panel? _header;
    private float _scaledFor;

    // Status page widgets refreshed by the timer
    private Label? _statusLine;
    private ListView? _alertList;

    public static readonly string[] PageNames = ["Status", "Alerts", "Characters", "Settings"];
    internal static readonly string[] SettingsSections = ["Phone", "Connect Claude", "Hue", "Data", "Optional modules", "Audio"];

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
        _pages["Characters"] = CharactersPage;
        _pages["Settings"] = SettingsPage;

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
        title.Location = new Point(64, 17);
        _header.Controls.AddRange([logo, title]);
        Controls.Add(_header); // added last, so it docks first (top, full width)

        _nav.Width = 170;
        _nav.Padding = new Padding(0, 12, 0, 0);
        foreach (var name in PageNames)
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
    private bool Set(Action<ComputerConfig> change)
    {
        _selfChange = true;
        try
        {
            _computer.Configure(change);
            return true;
        }
        catch (Exception ex) when (ex is EngineInactiveException or IOException)
        {
            BeginInvoke(() =>
            {
                if (IsDisposed) return;
                ShowPage(_page);
                Toast(ex.Message);
            });
            return false;
        }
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
        => _content.Controls.Find("Page", true).OfType<FlowLayoutPanel>().FirstOrDefault() is { } page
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
            _statusLine = null;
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
        Name = "Page", FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, Padding = new Padding(0)
    };

    private static Label H(string text) => Theme.Label(text, Theme.Heading, Theme.Gold).Also(l => l.Margin = new Padding(0, 4, 0, 6));

    private static Label P(string text, int width = 560) => new Label
    {
        Text = text, AutoSize = true, MaximumSize = new Size(width, 0), ForeColor = Theme.Dim, Font = Theme.Body, Margin = new Padding(0, 0, 0, 10)
    };

    private CheckBox Toggle(string text, bool value, Action<bool> set)
    {
        var box = new CheckBox { Text = text, Checked = value, AutoSize = true, Margin = new Padding(0, 4, 0, 4), Cursor = Cursors.Hand };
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

    private Button Action(string text, Func<Task> onClick, int width = 0)
    {
        var b = new Button { Text = text, AutoSize = false, Width = Math.Max(width, Theme.TextWidth(text, Theme.Body) + 28), Height = 32, Margin = new Padding(0, 4, 8, 4) };
        b.Click += async (_, _) =>
        {
            try { await onClick(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.ExternalException)
            {
                if (!IsDisposed) Toast(ex.Message);
            }
        };
        return b;
    }

    private Button Action(string text, Action onClick, int width = 0)
        => Action(text, () => { onClick(); return Task.CompletedTask; }, width);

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
        var page = new TableLayoutPanel { ColumnCount = 1, RowCount = 4, Margin = Padding.Empty };
        page.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        page.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        page.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        page.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        page.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _statusLine = Theme.Label("", Theme.Heading, Theme.Text).Also(l => l.Margin = new Padding(0, 0, 0, 8));
        page.Controls.Add(_statusLine, 0, 0);
        page.Controls.Add(H("Recent alerts"), 0, 1);
        var alerts = _alertList = new ListView
        {
            Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, MultiSelect = false,
            HeaderStyle = ColumnHeaderStyle.Nonclickable, ShowItemToolTips = true,
            Font = Theme.Small, Margin = Padding.Empty
        };
        alerts.Columns.Add("Time", 60);
        alerts.Columns.Add("Type", 80);
        alerts.Columns.Add("Alert", 400);
        alerts.ClientSizeChanged += (_, _) =>
            alerts.AutoResizeColumn(2, ColumnHeaderAutoResizeStyle.HeaderSize);
        page.Controls.Add(alerts, 0, 2);

        var open = Action("Open kill", () =>
        {
            if (alerts.SelectedItems.Count > 0 && alerts.SelectedItems[0].Tag is Alert selected)
                OpenAlert(selected);
        }, 130).Also(b => b.Enabled = false);
        alerts.SelectedIndexChanged += (_, _) =>
        {
            var action = alerts.SelectedItems.Count > 0 && alerts.SelectedItems[0].Tag is Alert selected ? AlertActionFor(selected) : null;
            open.Text = action?.Label ?? "Open kill";
            open.Enabled = action is not null;
        };
        page.Controls.Add(Row(open, Action("Open alert log", () => Open(_computer.AlertLogPath))), 0, 3);
        return page;
    }

    private void RefreshStatus()
    {
        if (_statusLine is null || _alertList is null) return;
        var s = _computer.Summary;
        (string text, Color color) line = s.Setup is not null ? (s.Setup, Theme.Warn)
            : !s.Active ? ("Another instance is active", Theme.Dim)
            : s.Character is null ? ("Log in a character", Theme.Warn)
            : s.Online ? ($"{s.Character} · {s.System ?? "in space"}", Theme.Good)
            : ($"{s.Character} · Offline", Theme.Dim);
        _statusLine.Text = line.text;
        _statusLine.ForeColor = line.color;

        var alerts = _computer.Recent(60);
        if (alerts.Count == 0 && _alertList.Items.Count == 1 && _alertList.Items[0].Tag is null) return;
        if (alerts.Count > 0 && _alertList.Items.Count == alerts.Count && Equals(_alertList.Items[0].Tag, alerts[^1])) return;
        var selected = _alertList.SelectedItems.Count > 0 ? _alertList.SelectedItems[0].Tag as Alert : null;
        _alertList.BeginUpdate();
        _alertList.Items.Clear();
        foreach (var a in Enumerable.Reverse(alerts))
        {
            var item = new ListViewItem([a.Time.ToLocalTime().ToString("HH:mm"), a.Kind, a.Text])
            {
                Tag = a,
                ForeColor = a.Priority >= 2 ? Theme.Bad : a.Priority == 1 ? Theme.Warn : Theme.Dim,
                ToolTipText = a.Text
            };
            _alertList.Items.Add(item);
            item.Selected = Equals(a, selected);
        }
        if (alerts.Count == 0)
            _alertList.Items.Add(new ListViewItem(["", "", s.Active ? "No alerts yet" : "Open the active instance to see alerts"]) { ForeColor = Theme.Dim });
        _alertList.EndUpdate();
        _alertList.AutoResizeColumn(2, ColumnHeaderAutoResizeStyle.HeaderSize);
    }

    private const string NoSpeech = "No speech";
    private static readonly string[] DesktopAlertModes = ["Default", "Urgent", "Notable", NoSpeech, "Off"];

    private Control AlertsPage()
    {
        var c = _computer.Config;
        var page = Page();
        var sources = new FlowLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, FlowDirection = FlowDirection.TopDown,
            WrapContents = false, Margin = new Padding(0, 0, 16, 0)
        };
        sources.Controls.Add(H("Alert sources"));
        sources.Controls.Add(Toggle("Nearby kills", c.Killfeed, v => Set(x => x.Killfeed = v)));
        var radius = new NumericUpDown { Minimum = 0, Maximum = 30, Value = c.Radius, Width = 50 };
        radius.ValueChanged += (_, _) => { if (!_building) Set(x => x.Radius = (int)radius.Value); };
        sources.Controls.Add(Row(Theme.Label("Kill and intel range (jumps)").Also(l => l.Margin = new Padding(0, 7, 6, 0)), radius));
        sources.Controls.Add(Toggle("Intel channels", c.ChatIntel, v => Set(x => x.ChatIntel = v)));
        var channels = new TextBox { Text = string.Join(", ", c.IntelChannels), Width = 150, Margin = new Padding(0, 6, 6, 4), AccessibleName = "Channel name terms, comma-separated" };
        channels.PlaceholderText = "Channel name terms";
        sources.Controls.Add(Row(channels, Action("Save", () =>
        {
            var names = channels.Text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (Set(x => x.IntelChannels = names.ToList())) Toast("Saved.");
        })));
        sources.Controls.Add(Toggle("Tackle and ewar", c.CombatAlerts, v => Set(x => x.CombatAlerts = v)));
        sources.Controls.Add(Toggle("Jump reports", c.SystemReports, v => Set(x => x.SystemReports = v)));
        sources.Controls.Add(Toggle("Character watch", c.Watchers, v => Set(x => x.Watchers = v)));
        sources.Controls.Add(Toggle("Analyze EVE clipboard copies", c.ClipboardIntel, v => Set(x => x.ClipboardIntel = v)));
        sources.Controls.Add(Row(Action("Analyze clipboard", async () =>
        {
            if (_clipboard is null) return;
            var message = await _clipboard.AnalyzeClipboardAsync();
            if (!IsDisposed) Toast(message);
        }).Also(b => b.Enabled = _clipboard is not null)));
        sources.Controls.Add(Toggle("Urgent Windows notifications", c.Notifications, v => Set(x => x.Notifications = v)));

        sources.Controls.Add(H("Red list"));
        var red = new TextBox { Text = string.Join(", ", c.RedList), Width = 150, Margin = new Padding(0, 6, 6, 4), PlaceholderText = "Pilots, corps, alliances", AccessibleName = "Red list, comma-separated" };
        sources.Controls.Add(Row(red, Action("Save", () =>
        {
            var names = red.Text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (Set(x => x.RedList = names.ToList())) Toast("Saved.");
        })));

        var types = new FlowLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, FlowDirection = FlowDirection.TopDown,
            WrapContents = false, Margin = Padding.Empty
        };
        types.Controls.Add(H("Alert types"));
        foreach (var (kind, label) in EventRule.Kinds)
        {
            var mode = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 105, AccessibleName = label, Margin = new Padding(3, 1, 3, 1) };
            mode.Items.AddRange(DesktopAlertModes);
            mode.SelectedIndex = Array.IndexOf(DesktopAlertModes, AlertModeFor(c.Events.GetValueOrDefault(kind)));
            mode.SelectedIndexChanged += (_, _) =>
            {
                if (!_building && mode.SelectedItem is string choice)
                    Set(x =>
                    {
                        var rule = AlertRuleFor(choice, x.Events.GetValueOrDefault(kind));
                        if (rule is null) x.Events.Remove(kind);
                        else x.Events[kind] = rule;
                    });
            };
            types.Controls.Add(Row(Field(label).Also(l => { l.Width = 160; l.Margin = new Padding(0, 6, 8, 0); }), mode));
        }
        page.Controls.Add(Row(sources, types));
        return page;
    }

    internal static string AlertModeFor(EventRule? rule)
    {
        if (rule is { Enabled: true, Speak: false }) return NoSpeech;
        return EventRule.ModeOf(rule) switch
        {
            "urgent" => "Urgent",
            "notable" => "Notable",
            "off" => "Off",
            _ => "Default"
        };
    }

    internal static EventRule? AlertRuleFor(string choice, EventRule? current)
        => choice == NoSpeech
            ? EventRule.FromMode(current is { Enabled: true } ? EventRule.ModeOf(current) : "default", speak: false)
            : EventRule.FromMode(choice);

    private Control SettingsPage()
    {
        var header = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink };
        foreach (var label in SettingsSections)
            header.Controls.Add(Action(label, () => { if (label != _setting) ShowSetting(label); })
                .Also(b => { if (label == _setting) b.ForeColor = Theme.Gold; }));

        var body = _setting switch
        {
            "Phone" => PhonePage(),
            "Connect Claude" => ClaudePage(),
            "Hue" => HuePage(),
            "Data" => DataPage(),
            "Optional modules" => ModulesPage(),
            _ => AudioPage()
        };
        var panel = new Panel();
        body.Dock = DockStyle.Fill;
        header.Dock = DockStyle.Top;
        panel.Controls.Add(body);
        panel.Controls.Add(header);
        panel.Dock = DockStyle.Fill;
        return panel;
    }

    internal void ShowSetting(string name)
    {
        _setting = name;
        ShowPage("Settings");
    }

    private Control AudioPage()
    {
        var c = _computer.Config;
        var page = Page();
        page.Controls.Add(Toggle("Speak alerts", c.Voice, v => { Set(x => x.Voice = v); ShowSetting("Audio"); }));
        if (!c.Voice) return page;
        page.Controls.Add(Toggle("Chime before alerts", c.Chimes, v => Set(x => x.Chimes = v)));
        page.Controls.Add(Toggle("Lower EVE volume during speech", c.DuckEve, v => Set(x => x.DuckEve = v)));

        var speak = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 220 };
        speak.Items.AddRange(["Urgent only", "Urgent and notable", "All alerts"]);
        speak.SelectedIndex = 2 - c.SpeakPriority;
        speak.SelectedIndexChanged += (_, _) => { if (!_building && speak.SelectedIndex >= 0) Set(x => x.SpeakPriority = 2 - speak.SelectedIndex); };
        page.Controls.Add(Row(Field("Speak"), speak));

        var volume = new TrackBar { Minimum = 5, Maximum = 100, TickFrequency = 10, Value = (int)Math.Round(c.Volume * 100), Width = 240, AutoSize = false, Height = 30 };
        Debounced(volume, () => Set(x => x.Volume = volume.Value / 100.0));
        page.Controls.Add(Row(Field("Volume"), volume));

        var rate = new TrackBar { Minimum = -10, Maximum = 10, TickFrequency = 2, Value = c.VoiceRate, Width = 240, AutoSize = false, Height = 30 };
        Debounced(rate, () => Set(x => x.VoiceRate = rate.Value));
        page.Controls.Add(Row(Field("Speed"), rate));

        var voices = new List<(string Label, string? Name, bool Piper)> { ("Windows default", null, false) };
        foreach (var name in _computer.WindowsVoiceNames()) voices.Add((name, name, false));
        if (_setup.PiperInstalled)
            foreach (var name in _setup.InstalledVoices) voices.Add(($"Piper · {Pretty(name)}", name, true));
        var selectedVoice = voices.FindIndex(v => v.Piper == (c.VoiceEngine == "piper")
            && v.Name == (v.Piper ? c.PiperVoice : c.VoiceName));
        if (selectedVoice < 0)
        {
            selectedVoice = voices.Count;
            if (c.VoiceEngine == "piper") voices.Add(($"Piper · {Pretty(c.PiperVoice)}", c.PiperVoice, true));
            else voices.Add((c.VoiceName ?? "Windows default", c.VoiceName, false));
        }
        var voice = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 270 };
        voice.Items.AddRange(voices.Select(v => v.Label).ToArray());
        voice.SelectedIndex = selectedVoice;
        voice.SelectedIndexChanged += (_, _) =>
        {
            if (_building || voice.SelectedIndex < 0) return;
            var choice = voices[voice.SelectedIndex];
            Set(x =>
            {
                x.VoiceEngine = choice.Piper ? "piper" : "windows";
                if (choice.Piper) x.PiperVoice = choice.Name!;
                else x.VoiceName = choice.Name;
            });
        };
        page.Controls.Add(Row(Field("Voice"), voice));
        page.Controls.Add(Row(Action("Play sample", PreviewSpeech)));

        var piper = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 180 };
        var downloads = DataSetup.Voices.Keys.ToArray();
        piper.Items.AddRange(downloads.Select(Pretty).ToArray());
        piper.SelectedIndex = Math.Max(0, Array.IndexOf(downloads, c.PiperVoice));
        page.Controls.Add(Row(Field("Piper voice"), piper, Action("Download Piper (~63 MB)", () =>
        {
            var name = downloads[piper.SelectedIndex];
            if (Download($"Piper · {Pretty(name)}", ct => _setup.InstallPiperAsync(name, ct))
                && Set(x => { x.VoiceEngine = "piper"; x.PiperVoice = name; }))
                ShowSetting("Audio");
        })));

        page.Controls.Add(Toggle("Push-to-talk commands", c.VoiceCommands, v =>
        {
            if (Set(x => x.VoiceCommands = v)) ShowSetting("Audio");
        }));
        if (!c.VoiceCommands) return page;
        var hotkey = new TextBox { Text = c.VoiceCommandHotkey, Width = 180, Margin = new Padding(0, 4, 8, 4) };
        page.Controls.Add(Row(Field("Hotkey"), hotkey, Action("Save hotkey", () =>
        {
            if (VoiceCommands.ParseHotkey(hotkey.Text) is null)
            {
                Toast("Enter a hotkey like Ctrl+Alt+Space.");
                return;
            }
            if (Set(x => x.VoiceCommandHotkey = hotkey.Text.Trim())) Toast("Saved.");
        })));

        page.Controls.Add(Action("Commands", () =>
        {
            var commands = VoiceCommands.Phrases.DistinctBy(p => p.Value)
                .Where(p => !p.Value.Contains(':') || p.Value.StartsWith("rep:", StringComparison.Ordinal) || p.Value.EndsWith(":60", StringComparison.Ordinal))
                .Select(p => p.Key);
            MessageBox.Show(this, string.Join(Environment.NewLine, commands), "Push-to-talk commands");
        }));
        return page;
    }

    private Control CharactersPage()
    {
        var page = Page();
        var logins = _computer.IsDemo ? null : _sso.ReadLogins();
        IReadOnlyList<StoredCharacter> chars = logins?.Characters ?? Characters();
        if (logins?.Recovery is { } recovery)
            page.Controls.Add(P(recovery));
        foreach (var ch in chars)
        {
            var follow = _computer.Config.Character is null && chars.Count == 1 || string.Equals(_computer.Config.Character, ch.Name, StringComparison.OrdinalIgnoreCase);
            page.Controls.Add(Row(
                Theme.Label($"{ch.Name}{(follow ? "  · Followed" : "")}", Theme.Body, follow ? Theme.Gold : Theme.Text).Also(l => { l.AutoSize = false; l.Width = 260; l.Margin = new Padding(0, 9, 8, 0); }),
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
        page.Controls.Add(Row(Action("Log in to EVE", Login)));
        page.Controls.Add(Action("CCP account", () => Open("https://secure.eveonline.com/account")));
        return page;
    }

    private Control ClaudePage()
    {
        var page = Page();
        var cli = $"claude mcp add eve-board-computer -s user -- \"{ExePath}\"";
        page.Controls.Add(Theme.Label("Claude Code", Theme.Body, Theme.Text));
        page.Controls.Add(new TextBox { Text = cli, ReadOnly = true, Multiline = true, Width = 510, Height = 44, Margin = new Padding(0, 4, 0, 4) });
        page.Controls.Add(Row(Action("Copy command", () => { Clipboard.SetText(cli); Toast("Command copied."); })));
        var json = "{\n  \"mcpServers\": {\n    \"eve-board-computer\": { \"command\": \"" + ExePath.Replace("\\", "\\\\") + "\" }\n  }\n}";
        page.Controls.Add(Theme.Label("Claude Desktop (claude_desktop_config.json)", Theme.Body, Theme.Text).Also(l => l.Margin = new Padding(0, 12, 0, 0)));
        page.Controls.Add(new TextBox { Text = json.Replace("\n", Environment.NewLine), ReadOnly = true, Multiline = true, Width = 510, Height = 96, Margin = new Padding(0, 4, 0, 4), Font = new Font("Consolas", 9f) });
        page.Controls.Add(Row(Action("Copy config", () => { Clipboard.SetText(json); Toast("Config copied."); }),
            Action("Strategist prompt", () => Open(TrayApp.RepoUrl + "/blob/main/docs/strategist-prompt.md"))));
        return page;
    }

    private Control PhonePage()
    {
        var page = Page();
        var c = _computer.Config;
        AddDashboardSettings(page, c);
        page.Controls.Add(H("Push alerts"));
        page.Controls.Add(Theme.Label("Urgent push URL (ntfy or Discord)"));
        var push = new TextBox { Text = c.PushUrl ?? "", Width = 325, Margin = new Padding(0, 4, 8, 4) };
        page.Controls.Add(Row(push,
            Action("Save", () =>
            {
                var url = push.Text.Trim();
                if (url.Length > 0 && !Ambient.IsPushUrl(url))
                {
                    Toast("Enter an HTTPS push URL.");
                    return;
                }
                if (Set(x => x.PushUrl = url.Length == 0 ? null : url)) Toast("Saved.");
            }),
            Action("Test push", async () =>
            {
                if (!Ambient.IsPushUrl(push.Text.Trim()))
                {
                    Toast("Enter an HTTPS push URL.");
                    return;
                }
                var sent = await _computer.Ambient.PushAsync(push.Text.Trim(), "EVE Board Computer", "EVE Board Computer test alert", false, CancellationToken.None);
                if (!IsDisposed) Toast(sent ? "Test sent." : "Push failed. Check the URL.");
            })));
        var idle = new NumericUpDown { Minimum = 0, Maximum = 120, Value = c.PushIdleMinutes, Width = 70 };
        idle.ValueChanged += (_, _) => { if (!_building) Set(x => x.PushIdleMinutes = (int)idle.Value); };
        page.Controls.Add(Row(Theme.Label("Idle minutes before push (0 = always)").Also(l => l.Margin = new Padding(0, 7, 6, 0)), idle));
        return page;
    }

    private void AddDashboardSettings(FlowLayoutPanel page, ComputerConfig c)
    {
        IReadOnlyList<(string Url, string Kind)> addresses = !c.WebUi ? [] : _computer.IsDemo
            ? [("http://192.168.1.4:8790", "local network"), ("http://100.64.0.10:8790", "Tailscale")]
            : WebUiServer.Addresses(c.WebUiPort);
        page.Controls.Add(Toggle("Enable phone dashboard", c.WebUi, v => { Set(x => x.WebUi = v); ShowSetting("Phone"); }));
        page.Controls.Add(Action(_phoneAdvanced ? "Hide advanced" : "Advanced", () =>
        {
            _phoneAdvanced = !_phoneAdvanced;
            ShowSetting("Phone");
        }));
        if (_phoneAdvanced)
        {
            var port = new NumericUpDown { Minimum = 1024, Maximum = 65535, Value = c.WebUiPort, Width = 90 };
            page.Controls.Add(Row(Field("Port"), port, Action("Save port", () =>
            {
                if (Set(x => x.WebUiPort = (int)port.Value)) ShowSetting("Phone");
            })));
            foreach (var (url, kind) in addresses)
                page.Controls.Add(Row(Theme.Label($"{url} · {kind}").Also(l => l.Margin = new Padding(0, 6, 8, 0)),
                    Action("Copy", () => { Clipboard.SetText(url); Toast("Copied."); })));
        }
        if (!c.WebUi)
        {
            page.Controls.Add(P("If Windows asks, allow Private networks only."));
            return;
        }
        if (!_computer.IsDemo && !_computer.Summary.Active)
        {
            page.Controls.Add(P("Pair devices from the active instance."));
            return;
        }

        var pin = _computer.IsDemo ? "0427" : WebUiAccess.NewPin();
        var (here, phone) = PairingLinks(c.WebUiPort, pin, addresses);
        if (phone.Length > 0)
            page.Controls.Add(Row(phone.Select(link => PairingQr(link.Url, link.Label)).ToArray()));
        page.Controls.Add(Row(Theme.Label($"PIN  {pin}", Theme.Heading, Theme.Text).Also(l => l.Margin = new Padding(0, 7, 12, 0)),
            Action("New PIN", () => ShowSetting("Phone")),
            Action("Open here", () => LaunchDashboard(here))));

        // Paired devices, each signed out on its own
        var sessions = _computer.IsDemo ? [] : WebUiAccess.Sessions();
        page.Controls.Add(H("Paired devices"));
        if (sessions.Count == 0)
            page.Controls.Add(P("No paired devices."));
        foreach (var sdev in sessions.OrderByDescending(x => x.LastSeen))
        {
            var hash = sdev.Hash;
            page.Controls.Add(Row(Theme.Label($"{sdev.Device} · Last seen {sdev.LastSeen.ToLocalTime():yyyy-MM-dd HH:mm}", Theme.Body, Theme.Text).Also(l => l.Margin = new Padding(0, 6, 8, 0)),
                Action("Sign out", () => { WebUiAccess.SignOut(hash); ShowSetting("Phone"); })));
        }
        if (sessions.Count > 1)
            page.Controls.Add(Row(Action("Sign out all devices", () => { WebUiAccess.SignOutAll(); Toast("All devices signed out."); ShowSetting("Phone"); })));
    }

    private static Control PairingQr(string url, string label)
    {
        using var generator = new QRCoder.QRCodeGenerator();
        using var data = generator.CreateQrCode(url, QRCoder.QRCodeGenerator.ECCLevel.M);
        using var qr = new QRCoder.PngByteQRCode(data);
        using var stream = new MemoryStream(qr.GetGraphic(6, [7, 9, 13], [217, 226, 236]));
        using var image = Image.FromStream(stream);
        var preview = new Bitmap(image);
        var picture = new PictureBox { Image = preview, SizeMode = PictureBoxSizeMode.Zoom, Size = new Size(168, 168), Margin = new Padding(0, 0, 0, 4) };
        picture.Disposed += (_, _) => preview.Dispose();
        var column = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false, Margin = new Padding(0, 6, 16, 0) };
        column.Controls.Add(Theme.Label(label, Theme.Body, Theme.Text).Also(l => l.Margin = new Padding(0, 0, 0, 4)));
        column.Controls.Add(picture);
        return column;
    }

    private Control HuePage()
    {
        var page = Page();
        var c = _computer.Config;
        page.Controls.Add(Theme.Label("Hue bridge IP address"));
        var bridge = new TextBox { Text = c.HueBridge ?? "", Width = 200, Margin = new Padding(0, 4, 8, 4) };
        page.Controls.Add(Row(bridge, Action("Find bridge", async () =>
        {
            try
            {
                var found = await _computer.Ambient.HueDiscoverAsync(CancellationToken.None);
                if (bridge.IsDisposed) return;
                if (found.Count > 0) bridge.Text = found[0];
                else Toast("No bridge found. Enter its IP address.");
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
            {
                if (!IsDisposed) Toast("Discovery failed. Enter the bridge IP address.");
            }
        })));
        page.Controls.Add(P("Press the bridge button, then select Pair within 30 seconds."));
        var paired = !string.IsNullOrEmpty(c.HueKey);
        page.Controls.Add(Row(
            Action("Pair", async () =>
            {
                var host = bridge.Text.Trim();
                try
                {
                    var key = await _computer.Ambient.HuePairAsync(host, CancellationToken.None);
                    if (IsDisposed) return;
                    if (Set(x => { x.HueBridge = host; x.HueKey = key; })) ShowSetting("Hue");
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or JsonException)
                {
                    if (!IsDisposed) MessageBox.Show(this, ex.Message, "Philips Hue");
                }
            }),
            Action("Test lights", async () =>
            {
                if (c.HueBridge is not { } host || c.HueKey is not { } key) return;
                var sent = await _computer.Ambient.HueFlashAsync(host, key, c.HueGroup, CancellationToken.None);
                if (!IsDisposed) Toast(sent ? "Test sent." : "Hue test failed. Check or re-pair the bridge.");
            }).Also(b => b.Enabled = paired),
            Action("Unpair", () =>
            {
                if (Set(x => { x.HueBridge = null; x.HueKey = null; })) ShowSetting("Hue");
            }).Also(b => b.Enabled = paired),
            Theme.Label(paired ? "Paired" : "Not paired").Also(l => l.Margin = new Padding(0, 10, 0, 0))));
        return page;
    }

    private Control DataPage()
    {
        var page = Page();
        if (_setup.DownloadProblem is { } problem) page.Controls.Add(P(problem));
        var status = _setup.Progress ?? (!_setup.SdeInstalled ? "EVE data missing"
            : !_setup.StaticsInstalled ? "Wormhole data missing"
            : _setup.SdeBuild is > 0 and var build ? $"EVE data · build {build}" : "EVE data installed");
        page.Controls.Add(P(status));
        page.Controls.Add(Row(Action("Update static data", () =>
        {
            Download("EVE static data", ct => _setup.UpdateAllAsync(ct));
            ShowSetting("Data");
        }), Action("Open data folder", () => Open(DataPaths.Root))));
        var baseline = DangerBaseline.Load();
        page.Controls.Add(Toggle("Historical danger baseline (~70 MB/month)", _computer.Config.DangerBaseline, v => Set(x => x.DangerBaseline = v)));
        page.Controls.Add(P(baseline is null ? "Not downloaded" : $"Data month · {baseline.Month[..4]}-{baseline.Month[4..]}"));
        page.Controls.Add(Toggle("Start with Windows", Autostart.Enabled, v => Autostart.Enabled = v));

        var version = typeof(MainWindow).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";
        page.Controls.Add(P($"EVE Board Computer {version} · MIT · Unaffiliated with CCP Games"));
        page.Controls.Add(Row(Action("Project page", () => Open(TrayApp.RepoUrl)), Action("Report a problem", () => Open(TrayApp.RepoUrl + "/issues"))));
        return page;
    }

    private Control ModulesPage()
    {
        var page = Page();
        page.Controls.Add(Toggle("Enable local modules (restart required)", _computer.Config.OptionalModules, v => Set(x => x.OptionalModules = v)));
        foreach (var f in EveBoardComputer.Modules.ModuleLoader.Scan())
        {
            var approved = _computer.Config.ApprovedModules.TryGetValue(f.Name, out var hash)
                && string.Equals(hash, f.Sha256, StringComparison.OrdinalIgnoreCase);
            var loaded = _computer.Modules.Where(m => m.Path.Equals(f.Path, StringComparison.OrdinalIgnoreCase)).ToList();
            var running = loaded.Any(m => m.Running);
            var state = running ? "Running" : loaded.Count > 0 ? "Stopped" : approved ? "Approved" : "Needs approval";
            page.Controls.Add(Row(Theme.Label($"{f.Name} · {state}").Also(l => l.Margin = new Padding(0, 9, 8, 0)),
                approved
                    ? Action("Revoke", () =>
                    {
                        if (!Set(x => x.ApprovedModules.Remove(f.Name))) return;
                        ShowSetting("Optional modules");
                        Toast(running ? "Revoked. Restart to stop." : "Revoked.");
                    })
                    : Action("Approve", () =>
                    {
                        var approval = MessageBox.Show(this, $"Modules run with your Windows permissions.\n\nSHA-256: {f.Sha256}",
                            $"Approve {f.Name}?", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
                        if (approval != DialogResult.Yes || !Set(x => x.ApprovedModules[f.Name] = f.Sha256)) return;
                        ShowSetting("Optional modules");
                        Toast("Approved. Restart to load.");
                    })));
        }
        return page;
    }

    // ---- actions ----

    private void PreviewSpeech()
    {
        try { _computer.Say("This is a voice preview.", 2); }
        catch (ToolUserException ex) { Toast(ex.Message); }
    }

    /// <summary>Login result when this window is already gone.</summary>
    public event Action<string>? LoginFinished;

    private void Login()
    {
        if (!_sso.Configured)
        {
            MessageBox.Show(this, "Set EveSso:ClientId in appsettings.json, then restart.", "EVE sign-in");
            return;
        }
        try
        {
            var (url, completion, opened) = _sso.BeginLogin();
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
            if (opened || (CanOpen(url) && Launch(url)))
                Toast("Choose a character on CCP’s sign-in page.");
            else
            {
                Clipboard.SetText(url);
                Toast("Paste the sign-in link in your browser.");
            }
        }
        catch (InvalidOperationException ex)
        {
            MessageBox.Show(this, ex.Message, "EVE Board Computer");
        }
    }

    private bool Download(string label, Func<CancellationToken, Task> work)
    {
        using var dialog = new ProgressDialog(label, work, () => _setup.Progress);
        dialog.ShowDialog(this);
        return dialog.Succeeded;
    }

    private void Toast(string text)
    {
        _toast.Show(text, this, ClientSize.Width / 2 - 120, ClientSize.Height - 60, 2500);
    }

    private static string Pretty(string voice) => voice switch
    {
        "en_GB-jenny_dioco-medium" => "Jenny (British)",
        "en_GB-alan-medium" => "Alan (British)",
        "en_US-amy-medium" => "Amy (American)",
        "en_US-lessac-medium" => "Lessac (American)",
        _ => voice
    };

    internal static (Uri Here, (string Url, string Label)[] Phone) PairingLinks(int port, string pin, IReadOnlyList<(string Url, string Kind)> addresses)
    {
        var fragment = $"pair={pin}";
        var phone = addresses.OrderBy(a => a.Kind != "Tailscale").DistinctBy(a => a.Kind)
            .Select(a => (Url: $"{a.Url}/#{fragment}", Label: a.Kind == "Tailscale" ? "Tailscale" : "LAN")).ToArray();
        return (DashboardAddress(port, fragment), phone);
    }

    private static Uri DashboardAddress(int port, string fragment)
        => new UriBuilder(Uri.UriSchemeHttp, "localhost", port) { Fragment = fragment }.Uri;

    internal static (string Label, string Target, bool Dashboard)? AlertActionFor(Alert alert)
    {
        if (alert.RuleId is "contract.first" or "contract.find")
        {
            var fragment = "contracts";
            if (!string.IsNullOrWhiteSpace(alert.Subject))
            {
                fragment += $"?want={Uri.EscapeDataString(alert.Subject)}";
                if (alert.Payload is { ValueKind: JsonValueKind.Object } payload
                    && payload.TryGetProperty("jumps", out var jumps) && jumps.ValueKind == JsonValueKind.Number
                    && jumps.TryGetInt32(out var distance) && distance is > 10 and <= 30)
                    fragment += $"&jumps={distance}";
            }
            return ("Open Contracts", fragment, true);
        }

        if (alert.Kind == "kill" && Uri.TryCreate(alert.Url, UriKind.Absolute, out var kill)
            && kill.Scheme == Uri.UriSchemeHttps && kill.Host == "zkillboard.com")
            return ("Open kill", kill.AbsoluteUri, false);

        return null;
    }

    internal void OpenAlert(Alert alert)
    {
        if (AlertActionFor(alert) is not { } action) return;
        if (!action.Dashboard)
        {
            Open(action.Target);
            return;
        }
        if (!_computer.Config.WebUi || !_computer.Summary.Active)
        {
            ShowSetting("Phone");
            Toast(_computer.Summary.Active ? "Enable the dashboard to open Contracts." : "Open Contracts from the active instance.");
            return;
        }
        LaunchDashboard(DashboardAddress(_computer.Config.WebUiPort, action.Target));
    }

    private void LaunchDashboard(Uri address)
    {
        if (!Launch(address.AbsoluteUri)) Toast("Could not open the dashboard.");
    }

    private void Open(string target)
    {
        if (!CanOpen(target) || !Launch(target)) Toast("Could not open the link or file.");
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
            _toast.Dispose();
            _computer.ConfigChanged -= OnConfigChanged;
        }
        base.Dispose(disposing);
    }
}

/// <summary>Modal download progress with cancel.</summary>
internal sealed class ProgressDialog : Form
{
    public bool Succeeded { get; private set; }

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
                Succeeded = true;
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

}
