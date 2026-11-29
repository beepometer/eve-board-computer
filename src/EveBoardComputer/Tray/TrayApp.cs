using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;
using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.Sde;
using EveBoardComputer.Setup;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace EveBoardComputer.Tray;

/// <summary>
/// The tray app: hosts the board computer and puts every switch in a
/// notification-area menu. One tray per Windows session.
/// </summary>
public static class TrayApp
{
    public const string RepoUrl = "https://github.com/beepometer/eve-board-computer";

    public static int Run(IHost host)
    {
        var args = Environment.GetCommandLineArgs();
        var render = Array.IndexOf(args, "--render-ui");
        if (render >= 0)
            return RenderUi(host, render + 1 < args.Length ? args[render + 1] : Environment.CurrentDirectory);
        var renderWeb = Array.IndexOf(args, "--render-web");
        if (renderWeb >= 0)
        {
            // The phone pages with sample data, photographed by headless Chrome (docs/images)
            var code = WebUi.WebUiDemo.Render(host.Services, renderWeb + 1 < args.Length ? args[renderWeb + 1] : Environment.CurrentDirectory);
            host.Dispose();
            return code;
        }
        var serveWeb = Array.IndexOf(args, "--serve-web");
        if (serveWeb >= 0)
        {
            // The same sample page for a browser on this PC, for a while (default 10 minutes)
            var code = WebUi.WebUiDemo.Serve(host.Services, serveWeb + 1 < args.Length && int.TryParse(args[serveWeb + 1], out var m) ? m : 10);
            host.Dispose();
            return code;
        }

        using var single = new Mutex(true, @"Local\EveBoardComputerTray", out var first);
        using var showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\EveBoardComputerShow");
        if (!first)
        {
            // Already running: bring its window up instead of a second icon
            showSignal.Set();
            return 0;
        }

        // The tray hosts the engine: a headless one (started on demand by Claude) hands over and exits
        EngineChannelServer.AskHeadlessEngineToYield();
        host.StartAsync().GetAwaiter().GetResult();
        var ui = new Thread(() =>
        {
            InitWinForms();
            using var context = new TrayContext(host.Services, showSignal);
            Application.Run(context);
        });
        ui.SetApartmentState(ApartmentState.STA);
        ui.Start();
        ui.Join();
        host.StopAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        host.Dispose();
        return 0;
    }

    private static void InitWinForms()
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
    }

    /// <summary>
    /// Docs/testing: render every page of the window to PNGs without starting
    /// the board computer (no network, no sound).
    /// </summary>
    private static int RenderUi(IHost host, string dir)
    {
        Directory.CreateDirectory(dir);
        var ui = new Thread(() =>
        {
            InitWinForms();
            var s = host.Services;
            s.GetRequiredService<BoardComputer>().UseDemoData();
            using var window = new MainWindow(s.GetRequiredService<BoardComputer>(), s.GetRequiredService<EveSsoService>(), s.GetRequiredService<DataSetup>())
            {
                StartPosition = FormStartPosition.Manual, Location = new Point(-4000, -4000), ShowInTaskbar = false
            };
            window.Show();
            foreach (var page in MainWindow.PageNames)
            {
                window.ShowPage(page);
                Application.DoEvents();
                using var bmp = new Bitmap(window.Width, window.Height);
                window.DrawToBitmap(bmp, new Rectangle(Point.Empty, window.Size));
                bmp.Save(Path.Combine(dir, $"window-{page.ToLowerInvariant()}.png"), System.Drawing.Imaging.ImageFormat.Png);

                // And the whole page when it scrolls (for checking long pages)
                var extra = window.PageOverflow();
                if (extra > 0)
                {
                    var normal = window.Height;
                    window.Height = normal + extra;
                    Application.DoEvents();
                    using var full = new Bitmap(window.Width, window.Height);
                    window.DrawToBitmap(full, new Rectangle(Point.Empty, window.Size));
                    full.Save(Path.Combine(dir, $"window-{page.ToLowerInvariant()}-full.png"), System.Drawing.Imaging.ImageFormat.Png);
                    window.Height = normal;
                }
            }
            window.Close();
        });
        ui.SetApartmentState(ApartmentState.STA);
        ui.Start();
        ui.Join();
        host.Dispose();
        return 0;
    }

    private sealed class TrayContext : ApplicationContext
    {
        private readonly BoardComputer _computer;
        private readonly EveSsoService _sso;
        private readonly DataSetup _setup;
        private readonly SdeService _sde;
        private readonly NotifyIcon _icon;
        private readonly ContextMenuStrip _menu = new();
        private readonly SynchronizationContext _ui;

        public TrayContext(IServiceProvider services, EventWaitHandle showSignal)
        {
            _computer = services.GetRequiredService<BoardComputer>();
            _sso = services.GetRequiredService<EveSsoService>();
            _setup = services.GetRequiredService<DataSetup>();
            _sde = services.GetRequiredService<SdeService>();
            _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();

            ToolStripManager.Renderer = new DarkMenuRenderer();
            _menu.Opening += (_, e) => { Build(); e.Cancel = false; };
            _icon = new NotifyIcon
            {
                Icon = LoadIcon(),
                Text = "EVE Board Computer",
                ContextMenuStrip = _menu,
                Visible = true
            };
            _icon.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ShowWindow(); };
            _icon.BalloonTipClicked += (_, _) => ShowWindow();
            _showWait = ThreadPool.RegisterWaitForSingleObject(showSignal, (_, _) => _ui.Post(_ => ShowWindow(), null), null, Timeout.Infinite, executeOnlyOnce: false);
            _clipboard = new ClipboardIntel(services);
            _services = services;
            _computer.ConfigChanged += OnConfigChanged;
            UpdateVoiceCommands();
            _computer.AlertRaised += OnAlert;
            Build();

            // First run (no character yet): open the window on the login page
            if (_sso.Characters.Count == 0)
                ShowWindow("Characters");
        }

        private MainWindow? _window;
        private readonly RegisteredWaitHandle _showWait;
        private readonly ClipboardIntel _clipboard;
        private readonly IServiceProvider _services;
        private VoiceCommands? _voiceCommands;
        private bool _disposed;

        private void OnConfigChanged() => _ui.Post(_ => UpdateVoiceCommands(), null);

        private void UpdateVoiceCommands()
        {
            if (_disposed) return;
            if (_computer.Config.VoiceCommands)
            {
                if (_voiceCommands is null) _voiceCommands = new VoiceCommands(_services);
                else _voiceCommands.Rebind();
            }
            else
            {
                _voiceCommands?.Dispose();
                _voiceCommands = null;
            }
        }

        private void ShowWindow(string? page = null)
        {
            if (_window is null || _window.IsDisposed)
            {
                _window = new MainWindow(_computer, _sso, _setup, page, _clipboard);
                _window.LoginFinished += message => _ui.Post(_ => Balloon("EVE Board Computer", message, ToolTipIcon.Info), null);
                _window.FormClosed += (_, _) => _window = null;
                _window.Show();
            }
            else
            {
                if (page is not null) _window.ShowPage(page);
                if (_window.WindowState == FormWindowState.Minimized) _window.WindowState = FormWindowState.Normal;
                _window.Activate();
            }
        }

        private static Icon LoadIcon()
        {
            try { return Icon.ExtractAssociatedIcon(Environment.ProcessPath!) ?? SystemIcons.Application; }
            catch (ArgumentException) { return SystemIcons.Application; }
        }

        private void OnAlert(Alert alert)
        {
            if (alert.Priority < 2 || !_computer.Config.Notifications) return;
            _ui.Post(_ => Balloon($"EVE: {alert.Kind}", alert.Text, ToolTipIcon.Warning), null);
        }

        private void Balloon(string title, string text, ToolTipIcon icon)
            => _icon.ShowBalloonTip(5000, title, text.Length > 250 ? text[..250] + "…" : text, icon);

        // ---- menu ----

        private void Build()
        {
            var c = _computer.Config;
            var s = _computer.Summary;
            _menu.Items.Clear();

            var open = new ToolStripMenuItem("Open EVE Board Computer") { Font = new Font(_menu.Font, FontStyle.Bold) };
            open.Click += (_, _) => ShowWindow();
            _menu.Items.Add(open);
            var state = s.Setup ?? (!s.Active ? "Passive: another instance is the active one"
                : s.Character is null ? "Active · no character logged in"
                : $"Active · {s.Character} · {(s.Online ? s.System ?? "online" : "offline")}");
            _menu.Items.Add(new ToolStripMenuItem(state) { Enabled = false });
            _menu.Items.Add(new ToolStripSeparator());

            // Voice
            var voice = new ToolStripMenuItem("Voice");
            voice.DropDownItems.Add(Check("Speak alerts", c.Voice, v => _computer.Configure(x => x.Voice = v)));
            voice.DropDownItems.Add(Check("Chime before alerts", c.Chimes, v => _computer.Configure(x => x.Chimes = v)));
            voice.DropDownItems.Add(Item("Test voice", () =>
            {
                try { _computer.Say("Board computer online. All systems nominal.", 2); }
                catch (ToolUserException ex) { Balloon("Audio", ex.Message, ToolTipIcon.Info); }
            }).Also(i => i.Enabled = c.Voice));
            var volume = new ToolStripMenuItem("Volume");
            foreach (var (label, value) in new[] { ("25%", 0.25), ("50%", 0.5), ("80%", 0.8), ("100%", 1.0) })
                volume.DropDownItems.Add(Radio(label, Math.Abs(c.Volume - value) < 0.01, () => _computer.Configure(x => x.Volume = value)));
            voice.DropDownItems.Add(volume);
            var speak = new ToolStripMenuItem("Speak");
            speak.DropDownItems.Add(Radio("Urgent only", c.SpeakPriority >= 2, () => _computer.Configure(x => x.SpeakPriority = 2)));
            speak.DropDownItems.Add(Radio("Notable and urgent", c.SpeakPriority == 1, () => _computer.Configure(x => x.SpeakPriority = 1)));
            speak.DropDownItems.Add(Radio("Everything", c.SpeakPriority <= 0, () => _computer.Configure(x => x.SpeakPriority = 0)));
            voice.DropDownItems.Add(speak);
            if (c.Voice) voice.DropDownItems.Add(BuildVoices(c));
            _menu.Items.Add(voice);

            // Alerts
            var alerts = new ToolStripMenuItem("Alerts");
            alerts.DropDownItems.Add(Check("Kills nearby (live killfeed)", c.Killfeed, v => _computer.Configure(x => x.Killfeed = v)));
            alerts.DropDownItems.Add(Check($"Intel channels ({string.Join(", ", c.IntelChannels)})", c.ChatIntel, v => _computer.Configure(x => x.ChatIntel = v)));
            alerts.DropDownItems.Add(Item("Set intel channels…", EditIntelChannels));
            alerts.DropDownItems.Add(Check("Tackle warnings (combat log)", c.CombatAlerts, v => _computer.Configure(x => x.CombatAlerts = v)));
            alerts.DropDownItems.Add(Check("Jump reports", c.SystemReports, v => _computer.Configure(x => x.SystemReports = v)));
            alerts.DropDownItems.Add(Check("Watchers (skills, industry, market, PI)", c.Watchers, v => _computer.Configure(x => x.Watchers = v)));
            alerts.DropDownItems.Add(Check("Windows notifications for urgent alerts", c.Notifications, v => _computer.Configure(x => x.Notifications = v)));
            var radius = new ToolStripMenuItem($"Range: {c.Radius} jumps");
            foreach (var r in new[] { 2, 3, 5, 8, 10, 15 })
                radius.DropDownItems.Add(Radio($"{r} jumps", c.Radius == r, () => _computer.Configure(x => x.Radius = r)));
            alerts.DropDownItems.Add(radius);
            _menu.Items.Add(alerts);

            // Recent alerts
            var recent = new ToolStripMenuItem("Recent alerts");
            var last = _computer.Recent(10);
            if (last.Count == 0) recent.DropDownItems.Add(new ToolStripMenuItem("(none yet)") { Enabled = false });
            foreach (var a in Enumerable.Reverse(last))
            {
                var text = a.Text;
                var url = a.Url;
                var item = new ToolStripMenuItem($"{a.Time.ToLocalTime():HH:mm}  {(text.Length > 90 ? text[..90] + "…" : text)}");
                if (url is not null) item.Click += (_, _) => Open(url);
                else item.Enabled = false;
                recent.DropDownItems.Add(item);
            }
            recent.DropDownItems.Add(new ToolStripSeparator());
            recent.DropDownItems.Add(Item("Open alert log", () => Open(_computer.AlertLogPath)));
            _menu.Items.Add(recent);

            // Characters
            var chars = new ToolStripMenuItem("Characters");
            foreach (var ch in _sso.Characters)
            {
                var item = new ToolStripMenuItem($"{ch.Name} ({ch.Scopes.Count} permissions)");
                item.DropDownItems.Add(Item("Follow this character", () => _computer.Configure(x => x.Character = ch.Name)));
                item.DropDownItems.Add(Item("Log out", () => _sso.Logout(ch.CharacterId)));
                chars.DropDownItems.Add(item);
            }
            chars.DropDownItems.Add(Item("Log in a character…", Login));
            _menu.Items.Add(chars);

            // Data
            var data = new ToolStripMenuItem("Data");
            data.DropDownItems.Add(new ToolStripMenuItem(_setup.SdeInstalled ? "EVE static data: installed" : "EVE static data: missing") { Enabled = false });
            data.DropDownItems.Add(Item("Update EVE static data", () => RunSetup("Static data", ct => _setup.UpdateAllAsync(ct))));
            data.DropDownItems.Add(Item("Open data folder", () => Open(DataPaths.Root)));
            _menu.Items.Add(data);

            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(Check("Start with Windows", Autostart.Enabled, v => Autostart.Enabled = v));
            _menu.Items.Add(Item("Connect to Claude…", ConnectClaude));
            _menu.Items.Add(Item("About / help", () => Open(RepoUrl)));
            _menu.Items.Add(Item("Quit", () =>
            {
                _icon.Visible = false;
                ExitThread();
            }));
        }

        private ToolStripMenuItem BuildVoices(ComputerConfig c)
        {
            var menu = new ToolStripMenuItem("Voice engine");
            menu.DropDownItems.Add(Radio("Windows voice", c.VoiceEngine != "piper", () => _computer.Configure(x => x.VoiceEngine = "windows")));
            var installed = _setup.InstalledVoices.ToHashSet();
            foreach (var name in DataSetup.Voices.Keys)
            {
                var label = $"Natural voice: {Pretty(name)}" + (installed.Contains(name) ? "" : " (download ~63 MB)");
                menu.DropDownItems.Add(Radio(label, c.VoiceEngine == "piper" && c.PiperVoice == name, () =>
                {
                    if (installed.Contains(name) && _setup.PiperInstalled)
                        _computer.Configure(x => { x.VoiceEngine = "piper"; x.PiperVoice = name; });
                    else
                        RunSetup($"Voice {Pretty(name)}", async ct =>
                        {
                            await _setup.InstallPiperAsync(name, ct);
                            _computer.Configure(x => { x.VoiceEngine = "piper"; x.PiperVoice = name; });
                        });
                }));
            }
            menu.DropDownItems.Add(new ToolStripSeparator());
            menu.DropDownItems.Add(new ToolStripMenuItem("Natural voices: Piper (MIT), offline") { Enabled = false });
            return menu;
        }

        private static string Pretty(string voice) => voice switch
        {
            "en_GB-jenny_dioco-medium" => "Jenny (British)",
            "en_GB-alan-medium" => "Alan (British)",
            "en_US-amy-medium" => "Amy (American)",
            "en_US-lessac-medium" => "Lessac (American)",
            _ => voice
        };

        // ---- actions ----

        private void Login()
        {
            if (!_sso.Configured)
            {
                MessageBox.Show("No EVE application Client ID is configured (EveSso:ClientId in appsettings.json).", "EVE Board Computer");
                return;
            }
            try
            {
                var (_, completion, _) = _sso.BeginLogin();
                Balloon("EVE login", "Finish the login in your browser.", ToolTipIcon.Info);
                completion.ContinueWith(t => _ui.Post(_ =>
                {
                    var r = t.IsCompletedSuccessfully ? t.Result : null;
                    Balloon("EVE login", r?.Message ?? "Login failed.", r?.Success == true ? ToolTipIcon.Info : ToolTipIcon.Error);
                }, null));
            }
            catch (InvalidOperationException ex)
            {
                MessageBox.Show(ex.Message, "EVE Board Computer");
            }
        }

        private void RunSetup(string label, Func<CancellationToken, Task> work)
        {
            Balloon(label, "Downloading… (see the status line in this menu)", ToolTipIcon.Info);
            Task.Run(async () =>
            {
                try
                {
                    await work(CancellationToken.None);
                    _ui.Post(_ => Balloon(label, "Done.", ToolTipIcon.Info), null);
                }
                catch (Exception ex)
                {
                    _ui.Post(_ => Balloon(label, $"Failed: {ex.Message}", ToolTipIcon.Error), null);
                }
            });
        }

        private void EditIntelChannels()
        {
            var current = string.Join(", ", _computer.Config.IntelChannels);
            var value = Prompt("Intel channels",
                "Chat channels to watch for intel (comma-separated). A channel matches if its name contains any of these:", current);
            if (value is null) return;
            var list = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            _computer.Configure(x => x.IntelChannels = list);
        }

        private void ConnectClaude()
        {
            var command = $"claude mcp add eve-board-computer -s user -- \"{Environment.ProcessPath}\"";
            Clipboard.SetText(command);
            MessageBox.Show(
                "To use EVE Board Computer from Claude Code, run this command (copied to your clipboard):\n\n" + command +
                "\n\nFor Claude Desktop, add a server with this path as the command in claude_desktop_config.json (see the README).",
                "Connect to Claude", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private static void Open(string target) => MainWindow.Open(target);

        // ---- small helpers ----

        private static ToolStripMenuItem Item(string text, Action onClick)
        {
            var item = new ToolStripMenuItem(text);
            item.Click += (_, _) => onClick();
            return item;
        }

        private static ToolStripMenuItem Check(string text, bool on, Action<bool> set)
        {
            var item = new ToolStripMenuItem(text) { Checked = on, CheckOnClick = true };
            item.CheckedChanged += (_, _) => set(item.Checked);
            return item;
        }

        private static ToolStripMenuItem Radio(string text, bool on, Action select)
        {
            var item = new ToolStripMenuItem(text) { Checked = on };
            item.Click += (_, _) => select();
            return item;
        }

        private static string? Prompt(string title, string label, string value)
        {
            using var form = new Form
            {
                Text = title, FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterScreen,
                MinimizeBox = false, MaximizeBox = false, Width = 460, Height = 170, TopMost = true
            };
            var text = new Label { Text = label, Left = 12, Top = 10, Width = 420, Height = 36 };
            var box = new TextBox { Text = value, Left = 12, Top = 50, Width = 420 };
            var ok = new Button { Text = "OK", DialogResult = DialogResult.OK, Left = 276, Top = 84, Width = 75 };
            var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Left = 357, Top = 84, Width = 75 };
            form.Controls.AddRange([text, box, ok, cancel]);
            form.AcceptButton = ok;
            form.CancelButton = cancel;
            return form.ShowDialog() == DialogResult.OK ? box.Text : null;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _disposed = true;
                _computer.ConfigChanged -= OnConfigChanged;
                _computer.AlertRaised -= OnAlert;
                _showWait.Unregister(null);
                _clipboard.Dispose();
                _voiceCommands?.Dispose();
                _window?.Dispose();
                _icon.Dispose();
                _menu.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
