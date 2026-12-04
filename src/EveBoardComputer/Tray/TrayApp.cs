using System.Drawing;
using System.Windows.Forms;
using EveBoardComputer.Computer;
using EveBoardComputer.WebUi;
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
            var code = WebUi.WebUiDemo.Render(renderWeb + 1 < args.Length ? args[renderWeb + 1] : Environment.CurrentDirectory);
            host.Dispose();
            return code;
        }
        var serveWeb = Array.IndexOf(args, "--serve-web");
        if (serveWeb >= 0)
        {
            // The same sample page for a browser on this PC, for a while (default 10 minutes)
            var code = WebUi.WebUiDemo.Serve(serveWeb + 1 < args.Length && int.TryParse(args[serveWeb + 1], out var m) ? m : 10);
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
        Application.SetColorMode(SystemColorMode.Dark);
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
            using var window = new MainWindow(s)
            {
                StartPosition = FormStartPosition.Manual, ShowInTaskbar = false, FormBorderStyle = FormBorderStyle.None
            };
            window.Show();
            window.ShowConnectedDemo();
            Capture("ship", fullPage: false);
            window.WindowState = FormWindowState.Maximized;
            Capture("ship-maximized", fullPage: false);
            window.ShowFirstRunDemo(failed: false);
            Capture("first-run-maximized", fullPage: false);
            window.WindowState = FormWindowState.Normal;
            Capture("first-run");
            window.ShowSetting("Characters");
            Capture("settings-characters-signed-out");
            window.ShowSetting("Diagnostics");
            Capture("settings-diagnostics-downloading");
            window.ShowFirstRunDemo(failed: true);
            Capture("first-run-retry");
            window.ShowSetting("Diagnostics");
            Capture("settings-diagnostics-retry");
            window.ShowFirstRunDemo(failed: false, ready: true);
            Capture("first-run-ready");
            window.ShowSetting("Diagnostics");
            Capture("settings-diagnostics-ready");
            window.ShowConnectedDemo(quiet: true, docked: true);
            Capture("ship-docked-confessor");
            window.ShowConnectedDemo(undockCharge: true);
            Capture("ship-undock-no-charges");
            window.ShowConnectedDemo(quiet: true, singleOrder: true);
            Capture("ship-single-order");
            window.ShowConnectedDemo(quiet: true);
            Capture("ship-quiet");
            computer.MuteAlertsFor(TimeSpan.FromMinutes(30));
            window.RefreshView();
            Capture("ship-muted");
            computer.ResumeAlerts();
            window.DemoAssistant = MainWindow.AssistantDemo.Saved;
            window.ShowConnectedDemo(quiet: true);
            Capture("ship-assistant");
            window.DemoAssistant = MainWindow.AssistantDemo.None;
            ClickRow("ship-board-orders");
            Capture("trading-ship-orders");
            foreach (var state in new[] { "scans", "variants", "preview", "tracked", "flight" })
            {
                window.ShowPrepDemo(state);
                Capture(state switch
                {
                    "scans" => "scans", "flight" => "ship-trigger", _ => $"route-mission-{state}"
                });
            }
            window.ShowPage("Scans");
            window.Controls.Find("scan-D-scan", true).Single().Controls.Find("share", true)
                .OfType<Button>().Single().PerformClick();
            Capture("scans-share");
            window.DemoAssistant = MainWindow.AssistantDemo.Connected;
            window.ShowPage("Scans");
            Capture("scans-ask");
            using (var dialog = window.CreateScanPreviewDemo())
            {
                dialog.FormBorderStyle = FormBorderStyle.None;
                dialog.Show();
                Application.DoEvents();
                using var bmp = new Bitmap(dialog.Width, dialog.Height);
                dialog.DrawToBitmap(bmp, new Rectangle(Point.Empty, bmp.Size));
                bmp.Save(Path.Combine(dir, "window-scans-question.png"), System.Drawing.Imaging.ImageFormat.Png);
            }
            window.DemoAssistant = MainWindow.AssistantDemo.None;
            computer.Fight.SetMission("", null);
            window.ShowTradingDemo("review");
            Capture("trading-orders");
            window.DemoAssistant = MainWindow.AssistantDemo.Connected;
            window.ShowTradingDemo("review");
            Capture("trading-orders-ask");
            window.ShowTradingDemo("buy");
            Capture("trading-buy-ask");
            window.DemoAssistant = MainWindow.AssistantDemo.None;
            window.ShowTradingDemo("buy");
            Capture("trading-buy");
            window.ShowTradingDemo("unchecked");
            Capture("trading-unchecked");
            window.ShowTradingDemo("ownership");
            Capture("trading-ownership");
            window.ShowTradingDemo("basis");
            Capture("trading-missing-basis");
            ClickRow("order-lot-basis");
            Capture("trading-add-basis");
            window.ShowTradingDemo("all");
            Capture("trading-all");
            window.ShowTradingDemo("alt");
            Capture("trading-alt");
            window.ShowTradingDemo("empty");
            Capture("trading-empty");
            window.ShowTradingDemo("signed-out");
            Capture("trading-signed-out");
            window.ShowSetting("Characters");
            Capture("settings-characters-signed-out");
            window.ShowTradingDemo("performance");
            Capture("trading-performance");
            window.ShowTradingDemo("partial");
            Capture("trading-partial");
            ClickRow("performance-lot-basis");
            Capture("trading-sale-basis");
            var normalSize = window.Size;
            window.Size = window.MinimumSize;
            window.ShowTradingDemo("scroll");
            Capture("trading-performance-scroll");
            window.Size = normalSize;
            window.ShowTradingDemo("journal");
            Capture("trading-missing-journal");
            window.ShowTradingDemo("closed");
            Capture("trading-closed");
            foreach (var mode in new[] { "hubs", "haul", "contracts" })
            {
                window.ShowOpportunityDemo(mode);
                Capture($"trading-{mode}");
                if (mode == "haul")
                {
                    ClickRow("opportunity-action");
                    Capture("trading-haul-route");
                    ClickRow("route-shortest");
                    Capture("trading-haul-route-shortest");
                    ClickRow("route-safer");
                    ClickRow("haul-watch");
                    Capture("trading-haul-watch");
                    window.DeviateHaulWatchDemo();
                    Capture("trading-haul-off-route");
                }
            }
            window.DemoAssistant = MainWindow.AssistantDemo.Saved;
            window.ShowOpportunityDemo("haul");
            Capture("trading-haul-plan");
            window.ShowOpportunityDemo("haul", withoutQuotes: true);
            Capture("trading-haul-saved-only");
            window.DemoAssistant = MainWindow.AssistantDemo.BelowFloor;
            window.ShowOpportunityDemo("haul");
            Capture("trading-haul-below-floor");
            ClickRow("haul-plan-route");
            Capture("trading-haul-plan-route");
            window.DemoAssistant = MainWindow.AssistantDemo.None;
            window.ShowOpportunityMatchDemo();
            Capture("trading-contract-match");
            window.ShowRouteDemo();
            Capture("route");
            window.ShowRouteDemo("shortest");
            Capture("route-shortest");
            window.ShowRouteDemo("public");
            Capture("route-public");
            window.ShowRouteDemo("checking");
            Capture("route-checking");
            window.ShowRouteDemo("detour");
            Capture("route-detour");
            window.ShowRouteDemo("confirm-detour");
            Capture("route-confirm-detour");
            window.ShowRouteDemo("confirm");
            Capture("route-confirm");
            window.ShowRouteDemo("confirm-low-sec");
            Capture("route-confirm-low-sec");
            window.ShowRouteDemo("watching");
            Capture("route-watching");
            window.ShowRouteDemo("watching", setBy: "Codex");
            Capture("route-assistant");
            foreach (var state in new[] { "proposed", "armed", "paused" })
            {
                window.ShowRouteDemo("watching", assistantWatch: state);
                Capture($"route-assistant-watch-{state}");
            }
            window.ShowRouteDemo("off_route");
            Capture("route-off-route");
            window.ShowRouteDemo("unavailable");
            Capture("route-unavailable");
            foreach (var state in new[] { "auto", "stopped", "security", "evidence" })
            {
                window.ShowRerouteDemo(state);
                Capture($"ship-reroute-{state}");
                window.ShowPage("Route");
                Capture($"route-reroute-{state}");
                using var popup = new RerouteNotification(MainWindow.DemoReroute(state), _ => { });
                popup.Show();
                Application.DoEvents();
                using var shot = new Bitmap(popup.Width, popup.Height);
                popup.DrawToBitmap(shot, new Rectangle(Point.Empty, shot.Size));
                shot.Save(Path.Combine(dir, $"tray-reroute-{state}.png"), System.Drawing.Imaging.ImageFormat.Png);
            }
            window.ShowMultiboxDemo();
            Capture("ship-multibox");
            window.ShowPage("Route");
            Capture("route-multibox");
            window.EndMultiboxDemo();
            window.ShowRerouteDemo(null);
            window.ShowTimers();
            Capture("timers");
            computer.Settings.Freeze(new ComputerConfig { Watchers = false });
            window.ShowTimers();
            Capture("timers-checks-off");
            computer.Settings.Freeze(new ComputerConfig { Enabled = false });
            window.ShowTimers();
            Capture("timers-board-paused");
            computer.Settings.Freeze(new ComputerConfig());
            window.ShowTimers();
            ClickRow("inbox-order-1-1");
            Capture("timers-order");
            window.ShowTimers();
            ClickRow("inbox-order-2-6");
            Capture("timers-order-alt");
            window.ShowTimers(history: true);
            Capture("timers-history");
            window.OpenEvent(computer.Recent(1)[0]);
            Capture("timers-event");
            window.OpenFights();
            Capture("fights");
            Capture("fights-viewport", fullPage: false);
            window.Controls.Find("share", true).OfType<Button>().Single().PerformClick();
            Capture("fights-share");
            window.DemoAssistant = MainWindow.AssistantDemo.Connected;
            window.OpenFights();
            Capture("fights-ask");
            window.DemoAssistant = MainWindow.AssistantDemo.Saved;
            window.OpenFights();
            Capture("fights-debrief");
            window.DemoAssistant = MainWindow.AssistantDemo.None;
            window.ShowPartialReviewDemo();
            Capture("fights-partial");
            window.ShowLossDemo();
            Capture("fights-killmail");
            if (window.AbyssEnabled)
            {
                window.ShowLastAbyssRun();
                Capture("fights-abyss-run");
            }
            window.ShowTimers(fullDemo: true);
            Capture("timers-inbox");
            ClickRow("inbox-contract-1-710001");
            Capture("timers-contract");
            window.ShowTimers(fullDemo: true);
            ClickRow("inbox-contract-2-710002");
            Capture("timers-contract-partial");
            window.ShowContractDemo(expired: true);
            Capture("timers-contract-expired");
            window.ShowTimers();
            foreach (var section in MainWindow.SettingsSections)
            {
                window.ShowSetting(section);
                Capture($"settings-{section.ToLowerInvariant().Replace(' ', '-')}");
            }
            window.ShowModulesDemo();
            Capture("settings-modules");
            computer.Settings.Freeze(new ComputerConfig { AutoReroute = false });
            window.ShowRouteDemo("confirm");
            Capture("route-confirm-auto-reroute-off");
            computer.Settings.Freeze(new ComputerConfig { IntelAliases = new(StringComparer.OrdinalIgnoreCase) { ["TMA"] = "Tama" } });
            window.ShowIntelTestDemo(expired: false);
            Capture("settings-intel-channels-test");
            window.ShowIntelTestDemo(expired: false, cooldown: true);
            Capture("settings-intel-channels-cooldown");
            window.ShowIntelTestDemo(expired: true);
            Capture("settings-intel-channels-expired");
            window.ShowAssistantPromptDemo();
            Capture("settings-assistant-prompt");
            computer.Settings.Freeze(new ComputerConfig());
            window.ShowPairingDemo(paired: false);
            Capture("settings-phone-pairing");
            foreach (var state in new[] { TailscaleServe.State.CertificatesOff, TailscaleServe.State.Available,
                TailscaleServe.State.PortInUse, TailscaleServe.State.Unavailable })
            {
                window.ShowPairingDemo(paired: false, serve: state);
                Capture($"settings-phone-https-{state.ToString().ToLowerInvariant()}");
            }
            window.ShowPairingNetworkDemo();
            Capture("settings-phone-lan");
            window.ShowPairingDemo(paired: true);
            Capture("settings-phone-paired");
            window.ShowPairingDemo(paired: true, unavailable: true);
            Capture("settings-phone-unavailable");
            window.ShowPhoneAlertsSetupDemo(editing: false, subscribed: false);
            Capture("settings-alerts-no-phones");
            window.ShowPhoneAlertsSetupDemo(editing: false);
            Capture("settings-alerts-paired");
            window.ShowPhoneAlertsSetupDemo();
            Capture("settings-alerts-setup");
            computer.Settings.Freeze(new ComputerConfig { Voice = true, PushUrl = "https://ntfy.sh/demo", PushEvents = AwayAlerts.Deadlines | AwayAlerts.Gate });
            window.ShowPhoneAlertsSetupDemo(editing: false);
            Capture("settings-alerts-enabled");
            window.ShowPhoneAlertsSetupDemo(editing: false, subscribed: false);
            Capture("settings-alerts-ntfy");
            window.ShowPhoneAlertsSetupDemo(editing: false);
            computer.MuteAlertsFor(TimeSpan.FromMinutes(30));
            window.ShowSetting("Alerts");
            Capture("settings-alerts-muted");

            using var menu = CreateMenu();
            foreach (var muted in new[] { false, true })
            {
                BuildMenu(menu, muted, () => { }, () => { }, () => { }, () => { }, () => { }, () => { });
                menu.Show(window, new Point(16, 58));
                Application.DoEvents();
                using var bitmap = new Bitmap(menu.Width, menu.Height);
                menu.DrawToBitmap(bitmap, new Rectangle(Point.Empty, bitmap.Size));
                bitmap.Save(Path.Combine(dir, muted ? "tray-muted.png" : "tray-menu.png"), System.Drawing.Imaging.ImageFormat.Png);
                menu.Close();
            }

            computer.ResumeAlerts();
            computer.Settings.Freeze(new ComputerConfig { Voice = true });
            window.ShowSetting("Alerts");
            Capture("settings-voice");
            CapturePicker("settings-voice-open", "Voice");
            window.ShowSetting("Characters");
            CapturePicker("settings-contract-source-open", "Contract source");
            window.ShowSetting("Assistant");
            CapturePicker("settings-prompt-picker-open", "Prompt");
            window.ShowPrepDemo("variants");
            CapturePicker("route-mission-picker-open", "Mission variant");
            window.ShowPrepDemo("filters");
            CapturePicker("route-mission-level-open", "Mission level");
            window.ShowMultiboxDemo();
            CapturePicker("ship-pilot-picker-open", "Followed pilot");
            window.EndMultiboxDemo();
            window.ShowFightScrollDemo();
            Capture("fights-scroll", fullPage: false);
            window.ShowTradingDemo("all");
            CapturePicker("trading-pilot-picker-open", "Trading character");
            window.ShowOpportunityDemo("haul");
            CapturePicker("trading-haul-origin-open", "Origin");
            CapturePicker("trading-haul-destination-open", "Destination");
            window.ShowOpportunityDemo("contracts");
            CapturePicker("trading-contract-region-open", "Pickup region");
            window.Size = window.MinimumSize;
            window.ShowTradingDemo("all");
            Capture("trading-orders-minimum");
            window.Size = new Size(normalSize.Width + 260, normalSize.Height + 100);
            Capture("trading-orders-wide");
            window.ShowSetting("Diagnostics");
            Capture("settings-diagnostics-wide");

            void CapturePicker(string name, string label)
            {
                var picker = FindPicker(window);
                picker.Focus();
                picker.DroppedDown = true;
                try
                {
                    Application.DoEvents();
                    using var bmp = new Bitmap(window.Width, window.Height);
                    window.DrawToBitmap(bmp, new Rectangle(Point.Empty, bmp.Size));
                    Theme.DrawComboSelections(window, bmp);
                    Theme.DrawComboPopup(window, picker, bmp);
                    bmp.Save(Path.Combine(dir, $"window-{name}.png"), System.Drawing.Imaging.ImageFormat.Png);
                }
                finally { picker.DroppedDown = false; }

                ComboBox FindPicker(Control root)
                    => Pickers(root).Single(combo => combo.Visible && combo.AccessibleName == label);

                static IEnumerable<ComboBox> Pickers(Control root)
                    => root.Controls.Cast<Control>().SelectMany(child => child is ComboBox combo ? [combo] : Pickers(child));
            }

            void ClickRow(string name) => window.Controls.Find(name, true).OfType<Button>().Single().PerformClick();

            void Capture(string name, bool fullPage = true)
            {
                Application.DoEvents();
                using var bmp = new Bitmap(window.Width, window.Height);
                window.DrawToBitmap(bmp, new Rectangle(Point.Empty, window.Size));
                using var full = fullPage ? window.RenderFullPage(bmp) : null;
                Theme.DrawComboSelections(window, full ?? bmp);
                var suffix = full is null ? "" : "-full";
                (full ?? bmp).Save(Path.Combine(dir, $"window-{name}{suffix}.png"), System.Drawing.Imaging.ImageFormat.Png);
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

        private readonly NotifyIcon _icon;
        private readonly ContextMenuStrip _menu = CreateMenu();
        private readonly SynchronizationContext _ui;

        public TrayContext(IServiceProvider services, EventWaitHandle showSignal)
        {
            _computer = services.GetRequiredService<BoardComputer>();
            var roster = services.GetRequiredService<CharacterRoster>();
            _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();

            _menu.Opening += (_, e) => { Build(); e.Cancel = false; };
            _icon = new NotifyIcon
            {
                Icon = LoadIcon(),
                Text = "EVE Board Computer",
                ContextMenuStrip = _menu,
                Visible = true
            };
            _icon.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ShowWindow(); };
            _icon.BalloonTipClicked += (_, _) =>
            {
                var window = ShowWindow();
                if (_balloonEvent is { } alert) window.OpenEvent(alert);
            };
            _showWait = ThreadPool.RegisterWaitForSingleObject(showSignal, (_, _) => _ui.Post(_ => ShowWindow(), null), null, Timeout.Infinite, executeOnlyOnce: false);
            _clipboard = new ClipboardIntel(services);
            _services = services;
            _computer.ConfigChanged += OnConfigChanged;
            UpdateVoiceCommands();
            _computer.Interrupt += OnAlert;
            _computer.AlertRaised += OnRouteAlert;
            Build();

            _ = OpenIfSignedOutAsync();

            async Task OpenIfSignedOutAsync()
            {
                await roster.RefreshAsync().ConfigureAwait(false);
                _ui.Post(_ =>
                {
                    if (!_disposed && roster.Current is { Characters.Count: 0 }) ShowWindow();
                }, null);
            }
        }

        private MainWindow? _window;
        private Alert? _balloonEvent;
        private RerouteNotification? _rerouteNotification;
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

        private MainWindow ShowWindow()
        {
            if (_window is null || _window.IsDisposed)
            {
                _window = new MainWindow(_services, _clipboard);
                _window.FormClosed += (_, _) => _window = null;
                _window.Show();
            }
            else
            {
                if (_window.WindowState == FormWindowState.Minimized) _window.WindowState = FormWindowState.Normal;
                _window.Activate();
            }
            return _window!;
        }

        private static Icon LoadIcon()
        {
            try { return Icon.ExtractAssociatedIcon(Environment.ProcessPath!) ?? SystemIcons.Application; }
            catch (ArgumentException) { return SystemIcons.Application; }
        }

        private void OnAlert(Alert alert)
        {
            if (!_computer.Config.Notifications || !_computer.CanInterrupt(alert)) return;
            _ui.Post(_ =>
            {
                if (_disposed || !_computer.Config.Notifications || !_computer.CanInterrupt(alert)) return;
                var cue = alert.Delivery!;
                var text = string.Join(" · ", new[] { cue.Pilot, cue.Place, cue.Source,
                    cue.Deadline is { } due ? $"{EveTime.Stamp(due)} UTC" : EveTime.Age(cue.Observed, _computer.UtcNow) }.OfType<string>());
                if (alert.RuleId == GameLogFeature.UndockChargeWarning)
                    Balloon("EVE Board Computer", cue.Title, ToolTipIcon.Warning, alert);
                else
                    Balloon(cue.Title, text, ToolTipIcon.Warning, alert);
            }, null);
        }

        private void OnRouteAlert(Alert alert)
        {
            if (alert.RuleId == AssistantWatches.AlertRule)
            {
                _ui.Post(_ => ShowWatchAlert(alert), null);
                return;
            }
            if (alert.RuleId is not (RouteFeature.RerouteWarning or RouteFeature.RerouteResult or RouteFeature.RerouteStopped)) return;
            _ui.Post(_ =>
            {
                if (_disposed || alert.CharacterId is not { } pilotId) return;
                if (alert.RuleId == RouteFeature.RerouteStopped)
                {
                    if (_rerouteNotification is { IsDisposed: false, CanStop: true } notification
                        && notification.Notice.PilotId == pilotId) notification.Close();
                }
                if (!_computer.Config.Notifications || _computer.AlertsMutedUntil is not null) return;
                var state = _computer.Feature<RouteFeature>()?.RerouteView(_computer.PilotFixFor(pilotId));
                var cue = alert.RuleId switch
                {
                    RouteFeature.RerouteStopped => state?.AvoidedCamp ?? state?.Warning,
                    RouteFeature.RerouteWarning => state?.Warning,
                    _ => state?.Change
                };
                if (cue is null || cue.PilotId != alert.CharacterId) return;
                if (alert.RuleId == RouteFeature.RerouteWarning
                    && _rerouteNotification is { IsDisposed: false } reminder && reminder.Notice == state?.AvoidedCamp)
                {
                    Balloon(cue.Title, string.Join(" · ", new[] { cue.Pilot, cue.Place, cue.Detail }.OfType<string>()), ToolTipIcon.Warning);
                    return;
                }
                _rerouteNotification?.Dispose();
                _rerouteNotification = new(cue, action => MainWindow.StopReroute(_computer, action));
                _rerouteNotification.Show();
            }, null);
        }

        private void ShowWatchAlert(Alert alert)
        {
            if (_disposed || !_computer.Summary.Active || !_computer.Config.Notifications
                || _computer.AlertsMutedUntil is not null || alert.CharacterId is not { } pilotId
                || alert.Payload is not { } payload || !payload.TryGetProperty("watch_id", out var value)
                || !value.TryGetGuid(out var ruleId) || !payload.TryGetProperty("evidence_at", out var evidence)
                || !evidence.TryGetDateTime(out var at)) return;
            if (_computer.Feature<AssistantWatches>()?.DesktopAlert(pilotId, ruleId, alert.Subject, at)
                is not { LastMatch: { } hit } rule) return;
            Balloon(hit.Title, $"{rule.Pilot} · {hit.Place} · {hit.Source} · {rule.Actor} watch", ToolTipIcon.Warning);
        }

        private void Balloon(string title, string text, ToolTipIcon icon, Alert? alert = null)
        {
            if (_disposed) return;
            _balloonEvent = alert;
            _icon.ShowBalloonTip(5000, title, text.Length > 250 ? text[..250] + "…" : text, icon);
        }

        private void Build() => BuildMenu(_menu, _computer.AlertsMutedUntil is not null,
            () => ShowWindow(),
            () => ShowWindow().AnalyzeClipboard(),
            () => ShowWindow().OpenFights(),
            () =>
            {
                if (_computer.AlertsMutedUntil is null) _computer.MuteAlertsFor(TimeSpan.FromMinutes(30));
                else _computer.ResumeAlerts();
            },
            () => ShowWindow().PairPhone(),
            () =>
            {
                _icon.Visible = false;
                ExitThread();
            });

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _disposed = true;
                _computer.ConfigChanged -= OnConfigChanged;
                _computer.Interrupt -= OnAlert;
                _computer.AlertRaised -= OnRouteAlert;
                _rerouteNotification?.Dispose();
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
    private static void BuildMenu(ContextMenuStrip menu, bool muted, Action open, Action analyze,
        Action review, Action mute, Action pair, Action quit)
    {
        foreach (var old in menu.Items.Cast<ToolStripItem>().ToArray()) old.Dispose();
        menu.Items.Clear();
        menu.Items.AddRange([Item("Open", open), Item("Analyze clipboard", analyze), Item("Fights", review),
            Item(muted ? "Resume alerts" : "Mute 30 min", mute), Item("Pair phone", pair), Item("Quit", quit)]);

        static ToolStripMenuItem Item(string text, Action click)
        {
            var item = new ToolStripMenuItem(text);
            item.Click += (_, _) => click();
            return item;
        }
    }

    private static ContextMenuStrip CreateMenu() => new()
    {
        Renderer = new DarkMenuRenderer(), BackColor = Theme.Panel, ForeColor = Theme.Text,
        ShowImageMargin = false
    };

}
