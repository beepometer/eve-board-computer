using EveBoardComputer.Computer;
using System.Drawing;
using System.Windows.Forms;

namespace EveBoardComputer.Tray;

/// <summary>Actionable tray alert. Showing it leaves the EVE window focused.</summary>
internal sealed class RerouteNotification : Form
{
    private readonly System.Windows.Forms.Timer _expiry = new() { Interval = 15000 };

    protected override bool ShowWithoutActivation => true;

    internal RouteFeature.RouteNotice Notice { get; }
    internal bool CanStop => Notice.StopRouteId is not null;

    internal RerouteNotification(RouteFeature.RouteNotice cue, Action<RouteFeature.RouteNotice> stop)
    {
        Notice = cue;
        Text = cue.Title;
        StartPosition = FormStartPosition.Manual;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        Padding = new Padding(1);
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        var content = new FlowLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, FlowDirection = FlowDirection.TopDown,
            WrapContents = false, Padding = new Padding(16, 10, 16, 12), MinimumSize = new Size(350, 0),
            BackColor = Theme.Panel
        };
        var header = new TableLayoutPanel { ColumnCount = 2, RowCount = 1, Size = new Size(318, 34), Margin = Padding.Empty };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 28));
        var title = Theme.Label(cue.Title, Theme.Title, CanStop ? Theme.Cyan : Theme.Warn);
        title.Anchor = AnchorStyles.Left;
        header.Controls.Add(title, 0, 0);
        var close = new Button { Text = "×", AccessibleName = "Dismiss", Size = new Size(28, 28), Margin = Padding.Empty };
        close.Click += (_, _) => Close();
        header.Controls.Add(close, 1, 0);
        content.Controls.Add(header);
        if (cue.Reason is { } reason)
            content.Controls.Add(Theme.Label(reason, Theme.Body, Theme.Warn).Also(label => label.MaximumSize = new Size(310, 0)));
        var declined = cue.Title == RouteFeature.NotRerouted;
        if (!declined && cue.Place is { } place)
            content.Controls.Add(Theme.Label(place, Theme.Body).Also(label => label.MaximumSize = new Size(310, 0)));
        var detail = Theme.Label(string.Join(" · ", new[] { declined ? cue.Place : null, cue.Pilot, cue.Detail }.OfType<string>()),
            declined ? Theme.Small : Theme.Body, Theme.Dim)
            .Also(label => label.MaximumSize = new Size(310, 0));
        content.Controls.Add(detail);
        if (cue.Attribution is { } credit)
        {
            var tooltip = new ToolTip();
            tooltip.SetToolTip(content, credit.Credit);
            Disposed += (_, _) => tooltip.Dispose();
        }
        if (CanStop)
        {
            var button = new Button { Text = "Stop", AutoSize = true, Padding = new Padding(7, 3, 7, 3) };
            button.Click += (_, _) =>
            {
                try
                {
                    stop(cue);
                    Close();
                }
                catch (RouteFeature.StopSaveException ex)
                {
                    detail.Text = ex.Message;
                }
                catch (InvalidOperationException)
                {
                    button.Visible = false;
                    detail.Text = "Stop unavailable";
                }
            };
            content.Controls.Add(button);
        }
        Controls.Add(content);
        Theme.Apply(this);
        BackColor = Theme.Border;
        close.FlatAppearance.BorderSize = 0;
        _expiry.Tick += (_, _) => Close();
        Shown += (_, _) =>
        {
            if (cue.Expires is { } expires)
            {
                var remaining = expires - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero)
                {
                    Close();
                    return;
                }
                _expiry.Interval = Math.Clamp((int)remaining.TotalMilliseconds, 1, (int)TimeSpan.FromMinutes(5).TotalMilliseconds);
            }
            var working = Screen.PrimaryScreen!.WorkingArea;
            Location = new Point(working.Right - Width - 12, working.Bottom - Height - 12);
            _expiry.Start();
        };
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _expiry.Dispose();
        base.Dispose(disposing);
    }
}
