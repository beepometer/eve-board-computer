using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace eve_mcp_server.Computer;

/// <summary>What the overlay shows; produced by the board computer once per second.</summary>
public sealed record OverlayState(string? System, double? Security, string? Ship, bool Online, int KillsNearby15m, string? LastKill,
    string? LastIntel, IReadOnlyList<Alert> Recent);

/// <summary>
/// Small always-on-top, click-through intel panel over the game (EVE must be
/// windowed or borderless). Runs on its own STA thread with a WinForms loop.
/// </summary>
public sealed class Overlay : IDisposable
{
    private readonly Func<OverlayState> _state;
    private readonly Func<ComputerConfig> _config;
    private Thread? _thread;
    private OverlayForm? _form;

    public Overlay(Func<OverlayState> state, Func<ComputerConfig> config)
    {
        _state = state;
        _config = config;
    }

    public bool Running => _thread is { IsAlive: true };

    public void Start()
    {
        if (Running || !OperatingSystem.IsWindows()) return;
        _thread = new Thread(() =>
        {
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Application.EnableVisualStyles();
            _form = new OverlayForm(_state, _config);
            Application.Run(_form);
        }) { IsBackground = true, Name = "eve-overlay" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
    }

    public void Stop()
    {
        var f = _form;
        if (f is not null && !f.IsDisposed)
            f.BeginInvoke(() => f.Close());
        _form = null;
    }

    public void Dispose() => Stop();

    private sealed class OverlayForm : Form
    {
        private readonly Func<OverlayState> _state;
        private readonly Func<ComputerConfig> _config;
        private readonly System.Windows.Forms.Timer _timer = new() { Interval = 1000 };
        private readonly Font _title = new("Segoe UI Semibold", 10f);
        private readonly Font _body = new("Segoe UI", 8.75f);
        private OverlayState? _current;

        public OverlayForm(Func<OverlayState> state, Func<ComputerConfig> config)
        {
            _state = state;
            _config = config;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            BackColor = Color.FromArgb(14, 18, 24);
            Size = new Size(360, 168);
            DoubleBuffered = true;
            Opacity = Math.Clamp(config().OverlayOpacity, 0.3, 1.0);
            _timer.Tick += (_, _) => Refresh_();
            _timer.Start();
            Refresh_();
        }

        // Layered + click-through + no taskbar/alt-tab + never takes focus
        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x80000 | 0x20 | 0x80 | 0x8000000;
                return cp;
            }
        }

        protected override bool ShowWithoutActivation => true;

        private void Refresh_()
        {
            _current = _state();
            var cfg = _config();
            Opacity = Math.Clamp(cfg.OverlayOpacity, 0.3, 1.0);
            var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
            const int margin = 12;
            var x = cfg.OverlayCorner.EndsWith("left") ? area.Left + margin : area.Right - Width - margin;
            var y = cfg.OverlayCorner.StartsWith("bottom") ? area.Bottom - Height - margin : area.Top + margin + 40;
            if (Location.X != x || Location.Y != y) Location = new Point(x, y);
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            using var border = new Pen(Color.FromArgb(60, 120, 160), 1);
            g.DrawRectangle(border, 0, 0, Width - 1, Height - 1);
            var s = _current;
            if (s is null) return;

            var secColor = s.Security switch
            {
                >= 0.45 => Color.FromArgb(90, 200, 120),
                > 0 => Color.FromArgb(230, 170, 60),
                null => Color.Gray,
                _ => Color.FromArgb(230, 80, 80)
            };
            float y = 8;
            using var dim = new SolidBrush(Color.FromArgb(150, 165, 180));
            using var text = new SolidBrush(Color.FromArgb(220, 228, 236));
            using var sec = new SolidBrush(secColor);
            g.DrawString("◆ " + (s.System ?? "—").ToUpperInvariant(), _title, text, 10, y);
            var w = g.MeasureString("◆ " + (s.System ?? "—").ToUpperInvariant(), _title).Width;
            g.DrawString(s.Security is { } v ? $"{v:0.0}" : "", _title, sec, 10 + w, y);
            g.DrawString(s.Online ? (s.Ship ?? "") : "offline", _body, dim, 10 + w + 34, y + 2);
            y += 22;

            var killColor = s.KillsNearby15m >= 5 ? Color.FromArgb(230, 80, 80) : s.KillsNearby15m > 0 ? Color.FromArgb(230, 170, 60) : Color.FromArgb(90, 200, 120);
            using (var kb = new SolidBrush(killColor))
                g.DrawString($"Kills nearby (15 min): {s.KillsNearby15m}" + (s.LastKill is null ? "" : $"  · {s.LastKill}"), _body, kb, 10, y);
            y += 17;
            if (s.LastIntel is not null)
            {
                g.DrawString("Intel: " + Trim(s.LastIntel, 58), _body, text, 10, y);
                y += 17;
            }
            y += 3;
            foreach (var a in s.Recent.Reverse().Take(4))
            {
                var c = a.Priority >= 2 ? Color.FromArgb(240, 90, 90) : a.Priority == 1 ? Color.FromArgb(235, 190, 90) : Color.FromArgb(150, 165, 180);
                using var b = new SolidBrush(c);
                g.DrawString($"{a.Time.ToLocalTime():HH:mm}  {Trim(a.Text, 56)}", _body, b, 10, y);
                y += 16;
                if (y > Height - 16) break;
            }
        }

        private static string Trim(string t, int n)
        {
            var i = t.IndexOf(" https://", StringComparison.Ordinal);
            if (i > 0) t = t[..i];
            return t.Length > n ? t[..n] + "…" : t;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _timer.Dispose();
                _title.Dispose();
                _body.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
