using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;
using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.Logs;
using EveBoardComputer.Services.Abyss;
using EveBoardComputer.Setup;
using EveBoardComputer.WebUi;
using Microsoft.Extensions.DependencyInjection;

namespace EveBoardComputer.Tray;

internal sealed partial class MainWindow : Form
{
    private const int PageWidth = 680;
    private const int NavigationWidth = 132;
    private const int ScrollGutter = 20;
    private const int PageInset = 18;
    private readonly IServiceProvider _services;
    private readonly BoardComputer _computer;
    private readonly AbyssHistory? _abyssHistory;
    private readonly EveSsoService _sso;
    private readonly CharacterRoster _roster;
    private bool _refreshingRoster;
    private readonly DataSetup _setup;
    private readonly EveLogService _logs;
    private readonly WebUiServer _web;
    private readonly ClipboardIntel? _clipboard;
    private readonly Panel _content = new() { Dock = DockStyle.Fill };
    private readonly FlowLayoutPanel _nav = new()
    {
        Dock = DockStyle.Left, FlowDirection = FlowDirection.TopDown, WrapContents = false,
        BackColor = Theme.Panel
    };
    private readonly Label _notice = Theme.Label("", Theme.Body, Theme.Dim);
    private readonly System.Windows.Forms.Timer _refresh = new() { Interval = 1500 };
    private readonly CancellationTokenSource _lifetime = new();
    private string _page = "Ship";
    private string _setting = "Characters";
    private float _scaledFor;
    private bool _updating;
    private bool _saving;
    private Action? _refreshPage;
    internal bool AbyssEnabled => _abyssHistory is not null;

    private static readonly string[] Destinations = ["Ship", "Route", "Scans", "Fights", "Trading", "Timers", "Settings"];
    internal static readonly string[] SettingsSections = ["Characters", "Phone", "Alerts", AssistantSection, "Diagnostics"];

    public MainWindow(IServiceProvider services, ClipboardIntel? clipboard = null)
    {
        _services = services;
        _computer = services.GetRequiredService<BoardComputer>();
        _abyssHistory = services.GetService<AbyssHistory>();
        _sso = services.GetRequiredService<EveSsoService>();
        _roster = services.GetRequiredService<CharacterRoster>();
        _setup = services.GetRequiredService<DataSetup>();
        _logs = services.GetRequiredService<EveLogService>();
        _web = services.GetRequiredService<WebUiServer>();
        _clipboard = clipboard;
        Text = "EVE Board Computer";
        AutoScaleMode = AutoScaleMode.None;
        StartPosition = FormStartPosition.CenterScreen;
        try { Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!); } catch (ArgumentException) { }
        Controls.Add(_content);
        Controls.Add(_nav);
        _content.SizeChanged += (_, _) => LayoutContent();
        Theme.Apply(this);
        _refresh.Tick += (_, _) =>
        {
            _ = RefreshRosterAsync();
            RefreshView();
        };
        _computer.ConfigChanged += OnConfigChanged;
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        InitializeView();
        _refresh.Start();
        _ = RefreshRosterAsync();
    }

    internal void InitializeView()
    {
        ClientSize = Px(new Size(888, 608));
        if (StartPosition == FormStartPosition.CenterScreen) CenterToScreen();
        BuildChrome();
        ShowPage("Ship");
    }

    internal void RefreshView()
    {
        RefreshNavigation();
        _refreshPage?.Invoke();
    }

    private void LayoutContent()
    {
        var page = _content.Controls.Cast<Control>().FirstOrDefault(c => c != _notice);
        var inset = Px(PageInset);
        var gutter = Px(ScrollGutter);
        var extra = Math.Max(0, _content.ClientSize.Width - Px(PageWidth) - gutter - inset * 2);
        var left = inset + extra / 2;
        var right = inset + extra - extra / 2 + (page is FlowLayoutPanel ? 0 : gutter);
        _content.Padding = new Padding(left, Px(18), right, Px(12));
    }

    private async Task RefreshRosterAsync()
    {
        if (_computer.IsDemo || _refreshingRoster) return;
        _refreshingRoster = true;
        var prior = _roster.Current;
        try
        {
            await _roster.RefreshAsync();
            if (IsDisposed || ReferenceEquals(prior, _roster.Current)) return;
            if (_page is "Ship" or "Route" || _page == "Settings" && _setting == "Characters")
                ShowPage(_page);
            else RefreshView();
        }
        finally { _refreshingRoster = false; }
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        if (Math.Abs(S - _scaledFor) < 0.01f) return;
        BuildChrome();
        ShowPage(_page);
    }

    private void BuildChrome()
    {
        SuspendLayout();
        MinimumSize = SizeFromClientSize(Px(new Size(NavigationWidth + PageInset * 2 + PageWidth + ScrollGutter, 512)));
        foreach (Control old in _nav.Controls.Cast<Control>().ToArray()) old.Dispose();
        _nav.Width = NavigationWidth;
        _nav.Padding = new Padding(10, 18, 10, 0);
        foreach (var label in Destinations)
        {
            var button = new NavigationButton(label);
            BindAction(button, () =>
            {
                switch (label)
                {
                    case "Route":
                        ClearHaulRoute();
                        ShowRoute();
                        break;
                    case "Fights": ShowFight(null); break;
                    case "Timers": ShowTimers(); break;
                    default: ShowPage(label); break;
                }
                return Task.CompletedTask;
            });
            _nav.Controls.Add(button);
        }
        _nav.Scale(new SizeF(S, S));
        Theme.Apply(_nav);
        LayoutContent();
        _scaledFor = S;
        ResumeLayout();
    }

    private float S => DeviceDpi / 96f;
    private int Px(int value) => (int)Math.Round(value * S);
    private Size Px(Size size) => new(Px(size.Width), Px(size.Height));
    private Padding Px(Padding p) => new(Px(p.Left), Px(p.Top), Px(p.Right), Px(p.Bottom));

    internal Bitmap? RenderFullPage(Bitmap viewport)
    {
        if (_content.Controls.OfType<FlowLayoutPanel>().FirstOrDefault() is not { } page) return null;
        var extra = page.DisplayRectangle.Height - page.ClientSize.Height;
        if (extra <= 0) return null;

        // A top-level window is limited to the desktop height. Print the taller page control
        // into a bitmap so the last row is captured even on a small Windows test desktop.
        var original = page.Bounds;
        var location = page.PointToScreen(Point.Empty) - (Size)Location;
        var size = new Size(page.Width, page.Height + extra);
        var full = new Bitmap(viewport.Width, viewport.Height + extra);
        using (var graphics = Graphics.FromImage(full))
        using (var sidebar = new SolidBrush(Theme.Panel))
        {
            graphics.Clear(Theme.Back);
            graphics.FillRectangle(sidebar, 0, viewport.Height, _nav.Width, extra);
            graphics.DrawImageUnscaled(viewport, Point.Empty);
        }
        try
        {
            page.Dock = DockStyle.None;
            page.Bounds = new Rectangle(original.Location, size);
            page.DrawToBitmap(full, new Rectangle(location, size));
            return full;
        }
        catch
        {
            full.Dispose();
            throw;
        }
        finally
        {
            page.Bounds = original;
            page.Dock = DockStyle.Fill;
        }
    }

    internal void ShowPage(string page) => ShowPage(page, routeProgress: null);

    private void ShowPage(string page, Services.RouteService.Preview? routeProgress)
    {
        if (page != "Route" || _routeMission || _checkRouteOnOpen) CancelRouteCheck();
        _paintRoutePreview = null;
        _page = page;
        _refreshPage = null;
        _updating = true;
        _content.SuspendLayout();
        try
        {
            _content.Controls.Remove(_notice);
            foreach (Control old in _content.Controls.Cast<Control>().ToArray()) old.Dispose();
            _notice.Text = "";
            var body = page switch
            {
                "Ship" => ShipPage(),
                "Trading" => TradingPage(),
                "Settings" => SettingsPage(),
                "Route" => _routeMission ? MissionPage() : RoutePage(routeProgress),
                "Scans" => ScansPage(),
                "Timers" => TimersPage(),
                "Fights" => _showAbyssRun ? AbyssRunPage() : FightsPage(),
                _ => throw new ArgumentOutOfRangeException(nameof(page))
            };
            body.Scale(new SizeF(S, S));
            body.Dock = DockStyle.Fill;
            _notice.Dock = DockStyle.Bottom;
            _notice.Padding = Px(new Padding(0, 4, 0, 0));
            _notice.MaximumSize = Px(new Size(PageWidth, 0));
            _notice.Visible = false;
            _content.Controls.Add(body);
            _content.Controls.Add(_notice);
            LayoutContent();
            Theme.Apply(_content);
        }
        finally
        {
            _updating = false;
            _content.ResumeLayout();
        }
        RefreshView();
    }

    private void RefreshNavigation()
    {
        var timers = 0;
        var trading = 0;
        if (_computer.Config is { Enabled: true, Watchers: true } && _computer.Summary.Active && Characters().Count > 0)
        {
            var now = _computer.UtcNow;
            timers = DeadlineRows(InboxDeadlines(now), now)
                .Count(row => row.State == "ready" && (row.Item.At is not { } due || due <= now.AddHours(1)));
            timers += InboxContractMatches(now).Sum(group => group.Items.Count(item => item.Expires > now));
            trading = InboxTradingChecks().Sum(group => group.Items.Count(item => item.Coverage == "ready"));
        }
        foreach (NavigationButton button in _nav.Controls)
            button.SetState(button.Name == _page, button.Name switch { "Timers" => timers, "Trading" => trading, _ => 0 });
    }

    internal void ShowSetting(string section, bool intel = false)
    {
        _setting = section;
        _intelSettings = intel;
        ShowPage("Settings");
    }

    private bool Set(Action<ComputerConfig> change)
    {
        _saving = true;
        try
        {
            _computer.Configure(change);
            return true;
        }
        catch (Exception ex) when (ex is EngineInactiveException or IOException or UnauthorizedAccessException)
        {
            Feedback(ex switch
            {
                EngineInactiveException => "Open the active instance",
                SettingsLoadException => ex.Message,
                _ => "Settings could not be saved"
            }, Theme.Bad);
            return false;
        }
        finally { _saving = false; }
    }

    private void OnConfigChanged()
    {
        if (_saving || !IsHandleCreated || IsDisposed) return;
        try
        {
            BeginInvoke(() =>
            {
                if (!IsDisposed && _page == "Ship") ShowPage("Ship");
            });
        }
        catch (InvalidOperationException) { } // The window closed before the update could be queued.
    }

    private IReadOnlyList<StoredCharacter> Characters() => _computer.IsDemo
        ? _demoFirstRun ? [] : _demoMultibox
            ? [new(1, "Demo Pilot", "", [], DateTimeOffset.UtcNow), new(2, "Demo Trader", "", [], DateTimeOffset.UtcNow),
                new(3, "Demo Scout", "", [], DateTimeOffset.UtcNow), new(4, "Demo Hauler", "", [], DateTimeOffset.UtcNow)]
            : [new(1, "Demo Pilot", "", [], DateTimeOffset.UtcNow), new(2, "Demo Trader", "", [], DateTimeOffset.UtcNow)]
        : _roster.Current?.Characters ?? [];

    private StoredCharacter? Followed(IReadOnlyList<StoredCharacter> characters)
        => characters.FirstOrDefault(c => string.Equals(c.Name, _computer.Config.Character, StringComparison.OrdinalIgnoreCase))
        ?? characters.FirstOrDefault();

    private static FlowLayoutPanel Column(bool card = false) => new()
    {
        FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
        MinimumSize = card ? new Size(PageWidth, 0) : Size.Empty,
        Padding = card ? new Padding(16, 10, 16, 12) : Padding.Empty,
        Margin = card ? new Padding(0, 0, 0, 10) : Padding.Empty,
        BackColor = card ? Theme.Panel : Color.Transparent
    };

    private static FlowLayoutPanel Page() => new()
    {
        FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true
    };

    private static FlowLayoutPanel Row(params Control[] controls)
    {
        var row = new FlowLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false,
            Margin = new Padding(0, 1, 0, 1), BackColor = Color.Transparent
        };
        row.Controls.AddRange(controls);
        return row;
    }

    private static Control Heading(string text, bool utc = false)
    {
        var title = Theme.Label(text, Theme.Display).Also(l => l.Margin = new Padding(0, 0, 0, 12));
        return utc ? Row(title, Theme.Label("UTC", Theme.Small, Theme.Dim)
            .Also(l => l.Margin = new Padding(10, 13, 0, 0))).Also(r => r.Margin = Padding.Empty) : title;
    }

    private static Label Section(string text) => Theme.Label(text, Theme.Heading)
        .Also(l => l.Margin = new Padding(0, 4, 0, 6));

    private static Label Caption(string text, int width = PageWidth - 40, Color? color = null) => Theme.Label(text, Theme.Body, color ?? Theme.Dim)
        .Also(l => { l.MaximumSize = new Size(width, 0); l.Margin = new Padding(0, 2, 0, 5); });

    private static Label Field(string text, int width = 114) => Theme.Label(text, Theme.Body, Theme.Dim)
        .Also(l => { l.AutoSize = false; l.Size = new Size(width, 32); l.TextAlign = ContentAlignment.MiddleLeft; l.Margin = new Padding(0, 4, 8, 4); });

    private Button Action(string text, Func<Task> work, int width = 0, bool primary = false)
    {
        var button = ActionButton(text, width, primary);
        BindAction(button, work);
        return button;
    }

    private static Button ActionButton(string text, int width = 0, bool primary = false)
    {
        var button = new Button
        {
            Text = text, Width = Math.Max(width, Theme.TextWidth(text, Theme.Body) + 28), Height = 34,
            Margin = new Padding(0, 4, 8, 4), Font = Theme.Body, UseMnemonic = false
        };
        if (primary) Theme.Emphasize(button, true);
        return button;
    }

    private void BindAction(Button button, Func<Task> work)
    {
        button.Click += async (_, _) =>
        {
            try { await work(); }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.ExternalException)
            {
                Feedback("Action failed", Theme.Bad);
            }
        };
    }

    private Button Action(string text, Action work, int width = 0, bool primary = false)
        => Action(text, () => { work(); return Task.CompletedTask; }, width, primary);

    private static TextBox Input(string label, string? value = null, int width = 280) => new()
    {
        AccessibleName = label, PlaceholderText = label, Text = value ?? "", Width = width,
        Margin = new Padding(0, 9, 8, 4), Font = Theme.Body, ForeColor = Theme.Text, BackColor = Theme.Panel
    };

    private CheckBox Toggle(string text, bool value, Func<bool, bool> change)
    {
        var box = new CheckBox { Text = text, Checked = value, AutoSize = true, Margin = new Padding(0, 6, 0, 4) };
        box.CheckedChanged += (_, _) =>
        {
            if (_updating || change(box.Checked) || box.IsDisposed) return;
            _updating = true;
            box.Checked = !box.Checked;
            _updating = false;
        };
        return box;
    }

    private void Feedback(string? text, Color? color = null)
    {
        if (IsDisposed) return;
        _notice.Text = text ?? "";
        _notice.ForeColor = color ?? Theme.Dim;
        _notice.Visible = !string.IsNullOrEmpty(text);
    }

    private bool _signInPending;

    private async Task LoginAsync()
    {
        if (!await SignInAsync()) return;
        if (_page is "Ship" or "Route" or "Trading") ShowPage(_page);
        else if (_page == "Settings" && _setting is "Characters" or AssistantSection) ShowSetting(_setting);
    }

    private Task<bool> GrantAsync(StoredCharacter pilot, params string[] scopes)
    {
        var current = Characters().FirstOrDefault(c => c.CharacterId == pilot.CharacterId);
        if (current is null)
        {
            Feedback("Pilot signed out", Theme.Warn);
            return Task.FromResult(false);
        }
        scopes = SsoOptions.WithScopeDependencies(scopes);
        return scopes.All(current.Scopes.Contains) ? Task.FromResult(true)
            : SignInAsync(current, current.Scopes.Concat(scopes));
    }

    private async Task<bool> SignInAsync(StoredCharacter? pilot = null, IEnumerable<string>? scopes = null)
    {
        if (_computer.IsDemo || _signInPending) return false;
        _signInPending = true;
        try
        {
            var (url, completion, opened) = await Task.Run(() => pilot is null ? _sso.BeginLogin()
                : _sso.BeginLogin(pilot.CharacterId, scopes!));
            if (IsDisposed) return false;
            if (opened || (CanOpen(url) && Launch(url))) Feedback("CCP sign-in pending");
            else
            {
                Clipboard.SetText(url);
                Feedback("Sign-in link copied");
            }
            var result = await completion;
            if (IsDisposed) return false;
            if (!result.Success)
            {
                Feedback(result.Message, Theme.Bad);
                return false;
            }
            await _roster.RefreshAsync(force: true);
            if (IsDisposed) return false;
            _computer.Feature<PositionFeature>()?.CheckOnlineSoon();
            Feedback(null);
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or System.Net.HttpListenerException)
        {
            Feedback(ex.Message, Theme.Bad);
            return false;
        }
        finally { _signInPending = false; }
    }

    private void Open(string target)
    {
        if (!CanOpen(target) || !Launch(target)) Feedback("Could not open", Theme.Bad);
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
            CancelRouteCheck();
            _paintRoutePreview = null;
            _lifetime.Cancel();
            _lifetime.Dispose();
            if (!_computer.IsDemo) WebUiAccess.CancelPin(_pin);
            _notice.Dispose();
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
