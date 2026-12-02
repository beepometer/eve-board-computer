using System.Diagnostics;
using System.Runtime.InteropServices;
using EveBoardComputer.Tray;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Tests.Tray;

[Trait("Platform", "Windows")]
public sealed class WindowsAbyssHudSourceTests
{
    [Fact]
    public void CoveredLogsWindowClassAndProcessOncePerChange()
    {
        var logPath = Path.GetTempFileName();
        using var logger = LoggerFactory.Create(builder => builder.AddProvider(new FileLoggerProvider(logPath)));
        using var source = new WindowsAbyssHudSource(TimeProvider.System, logger.CreateLogger<WindowsAbyssHudSource>());
        using var process = Process.GetCurrentProcess();
        var hud = new WindowsAbyssHudSource.Rect(12, 12, 20, 20);
        nint target = 0, first = 0, second = 0;
        try
        {
            target = CreatePopup("STATIC");
            first = CreatePopup("STATIC");
            second = CreatePopup("BUTTON");
            Show(target, -1); // HWND_TOPMOST
            Show(first, -1);
            Show(target, first);
            Assert.True(source.Covered(target, hud));
            Assert.True(source.Covered(target, hud));

            Hide(first);
            Show(second, -1);
            Show(target, second);
            Assert.True(source.Covered(target, hud));
            Assert.True(source.Covered(target, hud));

            Hide(second);
            Show(target, 0); // HWND_TOP, within the topmost band
            Assert.False(source.Covered(target, hud));
            Show(second, -1);
            Show(target, second);
            Assert.True(source.Covered(target, hud));

            Assert.Collection(File.ReadAllLines(logPath),
                line => Identifies(line, "STATIC"), line => Identifies(line, "BUTTON"), line => Identifies(line, "BUTTON"));
        }
        finally
        {
            if (second != 0) DestroyWindow(second);
            if (first != 0) DestroyWindow(first);
            if (target != 0) DestroyWindow(target);
            File.Delete(logPath);
        }

        static nint CreatePopup(string className)
        {
            var window = CreateWindowExW(0, className, null, 0x80000000, 10, 10, 32, 32, 0, 0, 0, 0);
            Assert.NotEqual(nint.Zero, window);
            return window;
        }

        static void Show(nint window, nint insertAfter)
        {
            const uint flags = 0x0001 | 0x0002 | 0x0010 | 0x0040; // NOSIZE, NOMOVE, NOACTIVATE, SHOWWINDOW
            Assert.True(SetWindowPos(window, insertAfter, 0, 0, 0, 0, flags));
        }

        static void Hide(nint window)
        {
            const uint flags = 0x0001 | 0x0002 | 0x0004 | 0x0010 | 0x0080; // NOSIZE, NOMOVE, NOZORDER, NOACTIVATE, HIDEWINDOW
            Assert.True(SetWindowPos(window, 0, 0, 0, 0, 0, flags));
        }

        void Identifies(string line, string className)
        {
            Assert.Contains($"class {className}", line, StringComparison.OrdinalIgnoreCase);
            Assert.Contains($"process {process.ProcessName} (PID {process.Id})", line);
        }
    }

    [Fact]
    public void ClickThroughWindowRequiresConfirmedZeroOpacity()
    {
        const uint layeredClickThrough = 0x80000 | 0x20;
        const uint popup = 0x80000000;
        const uint colorKey = 0x01, opacity = 0x02;
        var window = CreateWindowExW(layeredClickThrough, "STATIC", null, popup, 0, 0, 32, 32, 0, 0, 0, 0);
        Assert.NotEqual(nint.Zero, window);
        try
        {
            Assert.False(WindowsAbyssHudSource.IsFullyTransparent(window));
            Assert.True(SetLayeredWindowAttributes(window, 0, 0, colorKey));
            Assert.False(WindowsAbyssHudSource.IsFullyTransparent(window));
            Assert.True(SetLayeredWindowAttributes(window, 0, 128, opacity));
            Assert.False(WindowsAbyssHudSource.IsFullyTransparent(window));
            Assert.True(SetLayeredWindowAttributes(window, 0, 0, opacity));
            Assert.True(WindowsAbyssHudSource.IsFullyTransparent(window));
        }
        finally { DestroyWindow(window); }
    }

    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowExW(uint exStyle, string className, string? title, uint style, int x, int y,
        int width, int height, nint parent, nint menu, nint instance, nint parameter);

    [DllImport("user32.dll")]
    private static extern bool SetLayeredWindowAttributes(nint window, uint colorKey, byte alpha, uint flags);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint window, nint insertAfter, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(nint window);
}
