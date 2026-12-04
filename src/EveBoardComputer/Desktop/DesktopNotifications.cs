using System.ComponentModel;
using System.Diagnostics;
using Avalonia.Threading;
using EveBoardComputer.Computer;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Desktop;

internal sealed class DesktopNotifications : IDisposable
{
    private readonly BoardComputer _computer;
    private readonly ILogger _log;
#if WINDOWS
    private readonly WindowsDesktopAlert _windows;
#endif
    private bool _disposed;

    internal DesktopNotifications(BoardComputer computer, ILogger log, Action<Alert> open)
    {
        _computer = computer;
        _log = log;
#if WINDOWS
        _windows = new WindowsDesktopAlert(open);
#endif
        computer.Interrupt += Alert;
    }

    private void Alert(Alert alert)
    {
        if (!_computer.Config.Notifications || !_computer.CanInterrupt(alert)) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed || !_computer.Config.Notifications || !_computer.CanInterrupt(alert)) return;
            var (title, detail) = Text(alert, _computer.UtcNow);
            try
            {
#if WINDOWS
                _windows.Show(alert, title, detail);
#else
                var start = OperatingSystem.IsMacOS() ? MacNotification(title, detail)
                    : Command("notify-send", "--app-name=EVE Board Computer", "--", title, detail);
                using var process = Process.Start(start);
#endif
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
            {
                _log.LogDebug(ex, "Desktop notification could not be shown");
            }
        });
    }

    internal static (string Title, string Detail) Text(Alert alert, DateTime now)
    {
        var cue = alert.Delivery!;
        if (alert.RuleId == GameLogFeature.UndockChargeWarning) return ("EVE Board Computer", cue.Title);
        var detail = string.Join(" · ", new[] { cue.Pilot, cue.Place, cue.Source,
            cue.Deadline is { } due ? $"{EveTime.Stamp(due)} UTC" : EveTime.Age(cue.Observed, now) }.OfType<string>());
        return (cue.Title, detail);
    }

#if !WINDOWS
    private static ProcessStartInfo MacNotification(string title, string detail) =>
        Command("/usr/bin/osascript", "-e", "on run argv", "-e", "display notification (item 2 of argv) with title (item 1 of argv)",
            "-e", "end run", "--", title, detail);

    private static ProcessStartInfo Command(string name, params string[] args)
    {
        var start = new ProcessStartInfo(name) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        return start;
    }
#endif

    public void Dispose()
    {
        _disposed = true;
        _computer.Interrupt -= Alert;
#if WINDOWS
        _windows.Dispose();
#endif
    }
}
