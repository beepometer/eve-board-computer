#if WINDOWS
using System.Runtime.InteropServices;
using EveBoardComputer.Desktop;
using Avalonia;
using Avalonia.Controls;

namespace EveBoardComputer.Setup;

internal sealed class WindowsDesktopAlert : IDesktopAlerts
{
    public async Task ShowAsync(BoardNotice notice, Action invoke, CancellationToken stop)
    {
        if (notice.Route is not null)
        {
            Window? popup = null;
            popup = BoardTray.Popup(notice, invoke, () => popup!.Close());
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            popup.Closed += (_, _) => closed.TrySetResult();
            var working = popup.Screens.Primary?.WorkingArea;
            if (working is { } area)
            {
                var scale = popup.Screens.Primary!.Scaling;
                var card = (Avalonia.Controls.Control)popup.Content!;
                card.Measure(new Avalonia.Size(354, double.PositiveInfinity));
                popup.Position = new PixelPoint(area.Right - (int)(366 * scale),
                    area.Bottom - (int)((card.DesiredSize.Height + 12) * scale));
            }
            popup.Opened += (_, _) =>
            {
                if (popup.TryGetPlatformHandle() is { } handle)
                    SetWindowLong(handle.Handle, -20, GetWindowLong(handle.Handle, -20) | 0x08000000); // WS_EX_NOACTIVATE
            };
            popup.Show();
            try { await closed.Task.WaitAsync(stop); }
            finally { popup.Close(); }
        }
        else
        {
            using var balloon = new WindowsBalloon(notice, invoke);
            await Task.Delay(Timeout.Infinite, stop);
        }
    }
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(nint window, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")] private static extern int SetWindowLong(nint window, int index, int value);
}
#endif
