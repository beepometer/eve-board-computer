using System.Drawing;
using System.Windows.Forms;
using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.Setup;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace EveBoardComputer.Tray;

/// <summary>
/// The tray app hosts the board computer. One tray per Windows session.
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
            var computer = s.GetRequiredService<BoardComputer>();
            computer.UseDemoData();
            using var window = new MainWindow(computer, s.GetRequiredService<EveSsoService>(), s.GetRequiredService<DataSetup>())
            {
                StartPosition = FormStartPosition.Manual, Location = new Point(-4000, -4000), ShowInTaskbar = false
            };
            window.Show();
            foreach (var page in MainWindow.PageNames)
            {
                window.ShowPage(page);
                Capture(page.ToLowerInvariant());
            }
            foreach (var section in MainWindow.SettingsSections)
            {
                window.ShowSetting(section);
                Capture($"settings-{section.ToLowerInvariant().Replace(' ', '-')}");
            }
            computer.Settings.Freeze(new ComputerConfig { Voice = true });
            window.ShowSetting("Audio");
            Capture("settings-audio-enabled");
            computer.Settings.Freeze(new ComputerConfig { WebUi = true });
            window.ShowSetting("Phone");
            Capture("settings-phone-pairing");
            window.Close();

            void Capture(string name)
            {
                Application.DoEvents();
                using var bmp = new Bitmap(window.Width, window.Height);
                window.DrawToBitmap(bmp, new Rectangle(Point.Empty, window.Size));
                Theme.DrawComboSelections(window, bmp);
                bmp.Save(Path.Combine(dir, $"window-{name}.png"), System.Drawing.Imaging.ImageFormat.Png);

                // And the whole page when it scrolls (for checking long pages)
                var extra = window.PageOverflow();
                if (extra > 0)
                {
                    var normal = window.Height;
                    window.Height = normal + extra;
                    Application.DoEvents();
                    using var full = new Bitmap(window.Width, window.Height);
                    window.DrawToBitmap(full, new Rectangle(Point.Empty, window.Size));
                    Theme.DrawComboSelections(window, full);
                    full.Save(Path.Combine(dir, $"window-{name}-full.png"), System.Drawing.Imaging.ImageFormat.Png);
                    window.Height = normal;
                }
            }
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
        private readonly NotifyIcon _icon;
        private readonly ContextMenuStrip _menu = new();
        private readonly SynchronizationContext _ui;

        public TrayContext(IServiceProvider services, EventWaitHandle showSignal)
        {
            _computer = services.GetRequiredService<BoardComputer>();
            _sso = services.GetRequiredService<EveSsoService>();
            _setup = services.GetRequiredService<DataSetup>();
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
            foreach (var item in _menu.Items.Cast<ToolStripItem>().ToArray())
                item.Dispose();
            _menu.Items.Clear();
            _menu.Items.Add(Item("Open", () => ShowWindow()));

            var recent = new ToolStripMenuItem("Recent alerts");
            var last = _computer.Recent(10);
            if (last.Count == 0) recent.DropDownItems.Add(new ToolStripMenuItem("No alerts yet") { Enabled = false });
            foreach (var alert in Enumerable.Reverse(last))
            {
                var text = alert.Text.Length > 90 ? alert.Text[..90] + "…" : alert.Text;
                var item = new ToolStripMenuItem($"{alert.Time.ToLocalTime():HH:mm}  {text}") { ToolTipText = alert.Text };
                if (MainWindow.AlertActionFor(alert) is { } action)
                    item.DropDownItems.Add(Item(action.Label, () =>
                    {
                        ShowWindow("Status");
                        _window?.OpenAlert(alert);
                    }));
                else item.Enabled = false;
                recent.DropDownItems.Add(item);
            }
            _menu.Items.Add(recent);
            _menu.Items.Add(Item("Quit", () =>
            {
                _icon.Visible = false;
                ExitThread();
            }));
        }

        private static ToolStripMenuItem Item(string text, Action onClick)
        {
            var item = new ToolStripMenuItem(text);
            item.Click += (_, _) => onClick();
            return item;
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
