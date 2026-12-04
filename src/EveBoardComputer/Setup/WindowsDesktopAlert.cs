#if WINDOWS
using System.Drawing;
using System.Windows.Forms;
using EveBoardComputer.Computer;

namespace EveBoardComputer;

internal sealed class WindowsDesktopAlert : IDisposable
{
    private readonly NotifyIcon _icon = new() { Icon = SystemIcons.Application, Text = "EVE Board Computer" };
    private Alert? _current;

    internal WindowsDesktopAlert(Action<Alert> open)
    {
        _icon.BalloonTipClicked += (_, _) =>
        {
            if (_current is { } alert) open(alert);
        };
        _icon.BalloonTipClosed += (_, _) => _icon.Visible = false;
    }

    internal void Show(Alert alert, string title, string detail)
    {
        _current = alert;
        _icon.Visible = true;
        _icon.ShowBalloonTip(5000, title, detail, ToolTipIcon.Warning);
    }

    public void Dispose() => _icon.Dispose();
}
#endif
