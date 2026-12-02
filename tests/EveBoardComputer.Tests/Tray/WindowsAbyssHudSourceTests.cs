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
        nint target = -1, above = 0;
        using var source = new WindowsAbyssHudSource(TimeProvider.System, logger.CreateLogger<WindowsAbyssHudSource>(),
            window => window == target ? above : 0);
        using var process = Process.GetCurrentProcess();
        var hud = new WindowsAbyssHudSource.Rect(12, 12, 20, 20);
        nint first = 0, second = 0;
        try
        {
            first = CreatePopup("STATIC");
            second = CreatePopup("BUTTON");
            Show(first);
            Show(second);
            above = first;
            Assert.True(source.Covered(target, hud));
            Assert.True(source.Covered(target, hud));

            above = second;
            Assert.True(source.Covered(target, hud));
            Assert.True(source.Covered(target, hud));

            above = 0;
            Assert.False(source.Covered(target, hud));
            above = second;
            Assert.True(source.Covered(target, hud));

            Assert.Collection(File.ReadAllLines(logPath),
                line => Identifies(line, "STATIC"), line => Identifies(line, "BUTTON"), line => Identifies(line, "BUTTON"));
        }
        finally
        {
            if (second != 0) DestroyWindow(second);
            if (first != 0) DestroyWindow(first);
            File.Delete(logPath);
        }

        static nint CreatePopup(string className)
        {
            var window = CreateWindowExW(0, className, null, 0x80000000, 10, 10, 32, 32, 0, 0, 0, 0);
            Assert.NotEqual(nint.Zero, window);
            return window;
        }

        static void Show(nint window)
        {
            const uint flags = 0x0001 | 0x0002 | 0x0004 | 0x0010 | 0x0040; // NOSIZE, NOMOVE, NOZORDER, NOACTIVATE, SHOWWINDOW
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
